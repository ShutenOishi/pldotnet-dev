/*
 * PL/.NET (pldotnet) - PostgreSQL support for .NET C# and F# as
 *             procedural languages (PL)
 *
 *
 * Copyright 2023 Brick Abode
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 *
 * pldotnet_spi.c
 *
 */

#include "pldotnet_spi.h"

#include <access/htup_details.h>
#include <ctype.h>
#include <access/xact.h>
#include <catalog/pg_proc.h>
#include <executor/tuptable.h>
#include <utils/builtins.h>
#include <miscadmin.h>
#include <mb/pg_wchar.h>
#include <utils/guc_tables.h>
#include <utils/inval.h>
#include <utils/syscache.h>
#include <utils/memutils.h>
#include <utils/resowner.h>

int pldotnet_max_spi_rows;

/* Backend-private kept plans. Never keep arguments, snapshots or tuples. */
#define MAX_PLAN_ARGS 64
#define MAX_PLAN_SQL 8192
typedef struct SpiPlan {
    SPIPlanPtr plan;
    char *sql;
    int nargs;
    Oid types[MAX_PLAN_ARGS];
    uint64 last_use;
} SpiPlan;

static SpiPlan plans[PLDOTNET_PLAN_LIMIT];
static int plan_capacity;
static uint64 plan_clock;
static bool plan_busy;
static bool invalidate_plans;
int pldotnet_max_spi_plans;

/* PostgreSQL revalidates a kept plan against its dependencies, search path
 * and RLS. Also refresh on new objects shadowing existing names, and on
 * changes to planning settings that don't invalidate a generic plan.
 *
 * Resolve variable addresses and group by storage type once. Hits then
 * compare the live settings without walking config_generic or dispatching
 * on each GUC's type. Enums also use int storage. */
static struct { bool *variable; bool value; } *plan_bools;
static struct { int *variable; int value; } *plan_ints;
static struct { double *variable; double value; } *plan_reals;
static struct { char **variable; char *value; } *plan_strings;
static int nbools, nints, nreals, nstrings;
static Oid plan_role;
static int plan_security;

static void relation_changed(Datum arg, Oid relid) {
    invalidate_plans = true;
}

/* PG19 embeds the typed GUC fields and types the callback's cache ID. */
#if PG_VERSION_NUM >= 190000
#define GUC_STORAGE(g, kind) ((g)->_##kind.variable)
typedef SysCacheIdentifier PlanCacheId;
#else
#define GUC_STORAGE(g, kind) (((struct config_##kind *)(g))->variable)
typedef int PlanCacheId;
#endif

static void catalog_changed(Datum arg, PlanCacheId cache, uint32 hash) {
    invalidate_plans = true;
}

static void init_settings(void) {
    int n, count = 0;
#if PG_VERSION_NUM >= 160000
    struct config_generic **all = get_guc_variables(&n);
#else
    /* PG15 returns the backend's live table. Filter only a private copy. */
    struct config_generic **all;

    n = GetNumConfigOptions();
    all = palloc(sizeof(*all) * n);
    memcpy(all, get_guc_variables(), sizeof(*all) * n);
#endif

    for (int i = 0; i < n; ++i) {
        struct config_generic *g = all[i];

        /* Only retain stable built-in GUC pointers, never placeholders. */
        if (strchr(g->name, '.')) continue;
        if ((g->flags & GUC_EXPLAIN) ||
            (g->group >= QUERY_TUNING_METHOD && g->group <= QUERY_TUNING_OTHER) ||
            g->group == CLIENT_CONN_LOCALE || g->group == COMPAT_OPTIONS_PREVIOUS ||
#if PG_VERSION_NUM >= 170000
            g->group == COMPAT_OPTIONS_OTHER ||
#else
            g->group == COMPAT_OPTIONS_CLIENT ||
#endif
            !strcmp(g->name, "row_security") ||
            !strcmp(g->name, "work_mem") || !strcmp(g->name, "hash_mem_multiplier") ||
            !strcmp(g->name, "max_parallel_workers_per_gather"))
            all[count++] = g;
    }

    plan_strings = MemoryContextAllocZero(TopMemoryContext, sizeof(*plan_strings) * count);
    plan_reals = MemoryContextAllocZero(TopMemoryContext, sizeof(*plan_reals) * count);
    plan_ints = MemoryContextAllocZero(TopMemoryContext, sizeof(*plan_ints) * count);
    plan_bools = MemoryContextAllocZero(TopMemoryContext, sizeof(*plan_bools) * count);
    for (int i = 0; i < count; ++i) {
        struct config_generic *g = all[i];

        switch (g->vartype) {
            case PGC_BOOL: plan_bools[nbools++].variable = GUC_STORAGE(g, bool); break;
            case PGC_INT: plan_ints[nints++].variable = GUC_STORAGE(g, int); break;
            case PGC_ENUM: plan_ints[nints++].variable = GUC_STORAGE(g, enum); break;
            case PGC_REAL: plan_reals[nreals++].variable = GUC_STORAGE(g, real); break;
            case PGC_STRING: plan_strings[nstrings++].variable = GUC_STORAGE(g, string); break;
        }
    }
    pfree(all);
    CacheRegisterRelcacheCallback(relation_changed, (Datum)0);
    CacheRegisterSyscacheCallback(PROCOID, catalog_changed, (Datum)0);
    CacheRegisterSyscacheCallback(TYPEOID, catalog_changed, (Datum)0);
    CacheRegisterSyscacheCallback(COLLOID, catalog_changed, (Datum)0);
    CacheRegisterSyscacheCallback(CASTSOURCETARGET, catalog_changed, (Datum)0);
}

static void check_plan_context(void) {
    Oid role;
    int security;

    if (!plan_bools) init_settings();
    GetUserIdAndSecContext(&role, &security);
    if (role != plan_role || security != plan_security ||
        plan_capacity != pldotnet_max_spi_plans)
        invalidate_plans = true;
    for (int i = 0; i < nbools; ++i) {
        bool value = *plan_bools[i].variable;
        if (plan_bools[i].value != value) invalidate_plans = true;
        plan_bools[i].value = value;
    }
    for (int i = 0; i < nints; ++i) {
        int value = *plan_ints[i].variable;
        if (plan_ints[i].value != value) invalidate_plans = true;
        plan_ints[i].value = value;
    }
    for (int i = 0; i < nreals; ++i) {
        double value = *plan_reals[i].variable;
        if (plan_reals[i].value != value) invalidate_plans = true;
        plan_reals[i].value = value;
    }
    for (int i = 0; i < nstrings; ++i) {
        const char *s = *plan_strings[i].variable;

        if (!s) s = "";
        if (!plan_strings[i].value || strcmp(plan_strings[i].value, s)) {
            char *copy = MemoryContextStrdup(TopMemoryContext, s);
            invalidate_plans = true;
            if (plan_strings[i].value) pfree(plan_strings[i].value);
            plan_strings[i].value = copy;
        }
    }
    if (!invalidate_plans) return;
    for (int i = 0; i < plan_capacity; ++i) {
        if (plans[i].plan) SPI_freeplan(plans[i].plan);
        if (plans[i].sql) pfree(plans[i].sql);
        plans[i] = (SpiPlan){0};
    }
    plan_capacity = pldotnet_max_spi_plans;
    plan_role = role;
    plan_security = security;
    invalidate_plans = false;
}

/* Keep utility commands and string literals on the one-shot path. For
 * example, a timestamp literal 'now' must not freeze at prepare time. */
static bool cacheable_statement(const char *sql) {
    const char *s = sql + strspn(sql, " \t\r\n");

    if (strlen(sql) > MAX_PLAN_SQL) return false;
    if (!((pg_strncasecmp(s, "select", 6) == 0 ||
           pg_strncasecmp(s, "insert", 6) == 0 ||
           pg_strncasecmp(s, "update", 6) == 0 ||
           pg_strncasecmp(s, "delete", 6) == 0) && s[6] && strchr(" \t\r\n", s[6])))
        return false;
    for (; *s; ++s) {
        if (*s == ';') return s[1 + strspn(s + 1, " \t\r\n")] == '\0';
        if (*s == '\'' || (*s == '$' && !isdigit((unsigned char)s[1])))
            return false;
    }
    return true;
}

static SPIPlanPtr cached_plan(const char *sql, int count, Oid *types) {
    SpiPlan *slot = &plans[0];
    SPIPlanPtr plan;

    for (int i = 0; i < plan_capacity; ++i) {
        SpiPlan *entry = &plans[i];

        if (entry->plan && entry->nargs == count && strcmp(entry->sql, sql) == 0 &&
            (!count || memcmp(entry->types, types, count * sizeof(Oid)) == 0)) {
            entry->last_use = ++plan_clock;
            return entry->plan;
        }
        if (entry->last_use < slot->last_use) slot = entry;
    }

    /* Exact SQL hits have already passed the eligibility scan. */
    if (!cacheable_statement(sql)) return NULL;
    plan = SPI_prepare(sql, count, types);
    if (!plan) elog(ERROR, "SPI_prepare: %s", SPI_result_code_string(SPI_result));
    if (slot->plan) SPI_freeplan(slot->plan);
    if (slot->sql) pfree(slot->sql);
    *slot = (SpiPlan){0};
    slot->sql = MemoryContextStrdup(TopMemoryContext, sql);
    if (SPI_keepplan(plan) != 0) elog(ERROR, "SPI_keepplan failed");
    slot->plan = plan;
    slot->nargs = count;
    if (count) memcpy(slot->types, types, count * sizeof(Oid));
    slot->last_use = ++plan_clock;
    return plan;
}


/* Only used on the backend thread. A managed failure is consumed immediately
 * after the delegate returns, never by calling ereport across managed frames. */
static char failure_message[1024];
static int failure_state;
static bool spi_cancelled;

bool pldotnet_CancelPending(void) {
    /* On Windows, dispatch queued signals before inspecting the flags. */
    return spi_cancelled || (INTERRUPTS_PENDING_CONDITION() &&
           (QueryCancelPending || ProcDiePending || ClientConnectionLost));
}

int pldotnet_ManagedError(const char *state, const char *message) {
    int len = pg_mbcliplen(message, strlen(message), sizeof(failure_message) - 1);

    failure_state = ERRCODE_EXTERNAL_ROUTINE_EXCEPTION;
    if (strlen(state) == 5 && strspn(state, "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ") == 5)
        failure_state = MAKE_SQLSTATE(state[0], state[1], state[2], state[3], state[4]);
    memcpy(failure_message, message, len);
    failure_message[len] = '\0';
    return -1;
}

void pldotnet_CheckCompileResult(int result, const char *name) {
    CHECK_FOR_INTERRUPTS();
    /* Only -1 means the managed code supplied a fresh diagnostic. */
    if (result != 0)
        ereport(ERROR, (errcode(ERRCODE_INVALID_FUNCTION_DEFINITION),
                        errmsg("could not compile PL/C# function \"%s\"", name),
                        result == -1 ? errdetail_internal("%s", failure_message) : 0));
}

void pldotnet_CheckManagedResult(int result) {
    bool cancelled = spi_cancelled;

    spi_cancelled = false;
    CHECK_FOR_INTERRUPTS();
    if (cancelled)
        ereport(ERROR, (errcode(ERRCODE_QUERY_CANCELED),
                        errmsg("PL/C# SPI query cancelled")));
    if (result == -1)
        ereport(ERROR, (errcode(failure_state), errmsg_internal("%s", failure_message)));
}

/* A one-column by-value scalar can outlive the executor without copying
 * a tuple or retaining a slot. Decide from the actual result descriptor
 * on every execution, including after a kept plan has been revalidated. */
typedef struct ScalarReceiver {
    DestReceiver dest;
    DestReceiver *fallback;
    SpiScalar *scalar;
    uint64 rows;
} ScalarReceiver;

static void scalar_start(DestReceiver *dest, int operation, TupleDesc desc) {
    ScalarReceiver *receiver = (ScalarReceiver *)dest;

    if (desc->natts != 1 || !TupleDescAttr(desc, 0)->attbyval) {
        receiver->fallback = CreateDestReceiver(DestSPI);
        receiver->fallback->rStartup(receiver->fallback, operation, desc);
    } else {
        receiver->scalar->type = TupleDescAttr(desc, 0)->atttypid;
        receiver->scalar->isnull = true; /* also covers zero rows */
    }
}

static bool scalar_receive(TupleTableSlot *slot, DestReceiver *dest) {
    ScalarReceiver *receiver = (ScalarReceiver *)dest;

    if (receiver->fallback)
        return receiver->fallback->receiveSlot(slot, receiver->fallback);
    if (++receiver->rows == 1) {
        SpiScalar *scalar = receiver->scalar;

        scalar->value = slot_getattr(slot, 1, &scalar->isnull);
    }
    /* Keep executing through later errors, RETURNING and the row cap. */
    return true;
}

static void scalar_shutdown(DestReceiver *dest) {
    ScalarReceiver *receiver = (ScalarReceiver *)dest;

    if (receiver->fallback)
        receiver->fallback->rShutdown(receiver->fallback);
}

static void scalar_destroy(DestReceiver *dest) {
    /* Stack-owned. The fallback is PostgreSQL's permanent SPI receiver. */
}

static int execute_scalar_plan(SPIPlanPtr plan, int count, Oid *types,
                               Datum *values, const char *nulls, long limit,
                               SpiScalar *scalar, uint64 *rows, bool read_only) {
    ScalarReceiver receiver = {
        {scalar_receive, scalar_start, scalar_shutdown, scalar_destroy, DestSQLFunction},
        NULL, scalar, 0
    };
    SPIExecuteOptions options = {0};
    /* Like LOCAL_FCINFO, keep the flexible array aligned. This path only
     * accepts kept plans, whose argument count is bounded by MAX_PLAN_ARGS. */
    union {
        ParamListInfoData header;
        char bytes[offsetof(ParamListInfoData, params) + MAX_PLAN_ARGS * sizeof(ParamExternData)];
    } params;
    int rc;

    if (count) {
        Assert(count <= MAX_PLAN_ARGS);
        memset(&params.header, 0, offsetof(ParamListInfoData, params));
        options.params = &params.header;
        options.params->numParams = count;
        for (int i = 0; i < count; ++i) {
            ParamExternData *arg = &options.params->params[i];

            arg->ptype = types[i];
            arg->pflags = PARAM_FLAG_CONST;
            arg->value = values[i];
            arg->isnull = nulls[i] == 'n';
        }
    }
    options.read_only = read_only;
    options.dest = &receiver.dest;
    options.tcount = limit + 1;
    rc = SPI_execute_plan_extended(plan, &options);
    *rows = receiver.rows;
    return rc;
}

/* Both callers restore plan_busy on success and PostgreSQL ERROR. */
static void run_statement(const char *sql, int count, Oid *types, Datum *values,
                          const char *nulls, long limit, SpiScalar *scalar,
                          uint64 *processed, bool nested, bool read_only) {
    SPIPlanPtr plan = NULL;
    int rc;

    /* Re-entrant callers must not free or replace an outer active plan.
     * Guard preparation too, since parse analysis can run user code. */
    plan_busy = true;
    if (!nested && (pldotnet_max_spi_plans || plan_capacity))
        check_plan_context();
    if (!nested && plan_capacity && count <= MAX_PLAN_ARGS)
        plan = cached_plan(sql, count, types);
    if (plan && scalar)
        rc = execute_scalar_plan(plan, count, types, values, nulls, limit, scalar, processed, read_only);
    else if (plan)
        rc = SPI_execute_plan(plan, values, nulls, read_only, limit + 1);
    else
        rc = SPI_execute_with_args(sql, count, types, values, nulls, read_only, limit + 1);

    if (rc < 0)
        elog(ERROR, "SPI execution failed: %s", SPI_result_code_string(rc));
    if (*processed > (uint64)limit || (SPI_tuptable && SPI_tuptable->numvals > (uint64)limit))
        ereport(ERROR, (errcode(ERRCODE_PROGRAM_LIMIT_EXCEEDED),
                        errmsg("SPI result exceeds pldotnet.max_spi_rows (%ld)", limit)));
}

/* A query returned by a scalar handler runs with no intervening managed
 * frames. Errors propagate to the SQL caller, so no recovery subtransaction
 * is needed here. Never use this path for a call made from inside C#. */
Datum pldotnet_QueryScalar(FunctionCallInfo fcinfo, const char *sql, Oid expected) {
    HeapTuple tuple = SearchSysCache1(PROCOID, ObjectIdGetDatum(fcinfo->flinfo->fn_oid));
    Form_pg_proc proc;
    bool nested = plan_busy;
    SpiScalar scalar = {0};
    uint64 rows = 0;
    Datum values[FUNC_MAX_ARGS];
    char nulls[FUNC_MAX_ARGS];

    if (!HeapTupleIsValid(tuple))
        elog(ERROR, "PL/C# query function no longer exists");
    proc = (Form_pg_proc)GETSTRUCT(tuple);
    if (proc->pronargs != PG_NARGS() || PG_NARGS() > FUNC_MAX_ARGS)
        elog(ERROR, "PL/C# query argument count mismatch");
    for (int i = 0; i < PG_NARGS(); ++i) {
        values[i] = PG_GETARG_DATUM(i);
        nulls[i] = PG_ARGISNULL(i) ? 'n' : ' ';
    }
    PG_TRY();
    {
        run_statement(sql, PG_NARGS(), proc->proargtypes.values, values, nulls,
                      pldotnet_max_spi_rows, &scalar, &rows, nested,
                      proc->provolatile != PROVOLATILE_VOLATILE);
    }
    PG_FINALLY();
    {
        plan_busy = nested;
    }
    PG_END_TRY();
    ReleaseSysCache(tuple);

    if (SPI_tuptable && SPI_tuptable->tupdesc->natts == 1) {
        Form_pg_attribute attr = TupleDescAttr(SPI_tuptable->tupdesc, 0);

        scalar.type = attr->atttypid;
        scalar.isnull = true;
        if (SPI_tuptable->numvals) {
            Datum value = SPI_getbinval(SPI_tuptable->vals[0], SPI_tuptable->tupdesc, 1, &scalar.isnull);
            /* The returned Datum must outlive both the table and SPI_finish. */
            if (!scalar.isnull) scalar.value = SPI_datumTransfer(value, attr->attbyval, attr->attlen);
        }
    }
    if (SPI_tuptable) SPI_freetuptable(SPI_tuptable);
    if (scalar.type != expected)
        ereport(ERROR, (errcode(ERRCODE_DATATYPE_MISMATCH),
                        errmsg("PL/C# query must return one column of type %s", format_type_be(expected)),
                        errhint("Cast the result to the function's declared SQL return type.")));
    if (scalar.isnull) PG_RETURN_NULL();
    return scalar.value;
}

/* A PostgreSQL ERROR must not longjmp over a managed stack frame. Roll
 * back the failed statement before returning control to a C# catch block. */
static SPITupleTable *execute_statement(const char *sql, int count, Oid *types,
                                        Datum *values, const char *nulls,
                                        uint64 *processed, ErrorData **error, SpiScalar *scalar) {
    MemoryContext caller = CurrentMemoryContext;
    ResourceOwner owner = CurrentResourceOwner;
    SPITupleTable *volatile table = NULL;
    int nesting = GetCurrentTransactionNestLevel();
    long limit = pldotnet_max_spi_rows;
    bool nested = plan_busy;

    *error = NULL;
    *processed = 0;
    PG_TRY();
    {
        BeginInternalSubTransaction(NULL);
        run_statement(sql, count, types, values, nulls, limit, scalar, processed, nested, false);
        table = SPI_tuptable;
        if (!*processed) *processed = table ? table->numvals : SPI_processed;
        ReleaseCurrentSubTransaction();
    }
    PG_CATCH();
    {
        MemoryContextSwitchTo(caller);
        *error = CopyErrorData();
        FlushErrorState();
        if ((*error)->sqlerrcode == ERRCODE_QUERY_CANCELED)
            spi_cancelled = true;
        if (GetCurrentTransactionNestLevel() > nesting)
            RollbackAndReleaseCurrentSubTransaction();
        table = NULL;
    }
    PG_END_TRY();
    MemoryContextSwitchTo(caller);
    CurrentResourceOwner = owner;
    plan_busy = nested;
    return table;
}

SPITupleTable *pldotnet_SPIExecute(const char *sql, int count, Oid *types,
                                   Datum *values, const char *nulls,
                                   uint64 *processed, ErrorData **error) {
    return execute_statement(sql, count, types, values, nulls, processed, error, NULL);
}

SPITupleTable *pldotnet_SPIExecuteScalar(const char *sql, int count, Oid *types,
                                         Datum *values, const char *nulls,
                                         uint64 *processed, ErrorData **error, SpiScalar *scalar) {
    *scalar = (SpiScalar){0};
    return execute_statement(sql, count, types, values, nulls, processed, error, scalar);
}

/* Only PostgreSQL non-atomic contexts (e.g. a top-level CALL) allow this. */
void pldotnet_SPIEndTransaction(bool commit, ErrorData **error) {
    MemoryContext caller = CurrentMemoryContext;

    *error = NULL;
    PG_TRY();
    {
        if (commit)
            SPI_commit();
        else
            SPI_rollback();
    }
    PG_CATCH();
    {
        MemoryContextSwitchTo(caller);
        *error = CopyErrorData();
        FlushErrorState();
    }
    PG_END_TRY();
}

/* All fields are borrowed until the managed side copies them. */
const char *pldotnet_SPIError(ErrorData *error, const char **fields, int *position,
                              int *internal_position, int *line) {
    fields[0] = unpack_sql_state(error->sqlerrcode);
    fields[1] = error->detail;
    fields[2] = error->hint;
    fields[3] = error->internalquery;
    fields[4] = error->context;
    fields[5] = error->schema_name;
    fields[6] = error->table_name;
    fields[7] = error->column_name;
    fields[8] = error->datatype_name;
    fields[9] = error->constraint_name;
    fields[10] = error->filename;
    fields[11] = error->funcname;
    *position = error->cursorpos;
    *internal_position = error->internalpos;
    *line = error->lineno;
    return error->message;
}

void pldotnet_FreeErrorData(ErrorData *error) { FreeErrorData(error); }

int pldotnet_GetTableColumnNumber(SPITupleTable *table) {
    return table->tupdesc->natts;
}

void pldotnet_GetColProps(SPITupleTable *table, Oid *types, char **names) {
    for (int i = 0; i < table->tupdesc->natts; i++) {
        Form_pg_attribute attr = TupleDescAttr(table->tupdesc, i);
        types[i] = attr->atttypid;
        names[i] = NameStr(attr->attname);
    }
}

void pldotnet_GetRow(SPITupleTable *table, int row, Datum *values, bool *nulls) {
    heap_deform_tuple(table->vals[row], table->tupdesc, values, nulls);
}

/* One transition for the common positional scalar. A wider result still
 * takes the reader path so all columns undergo the usual type checks. */
Oid pldotnet_GetScalar(SPITupleTable *table, Datum *value, bool *isnull) {
    if (table->tupdesc->natts != 1 || table->numvals == 0) return InvalidOid;
    heap_deform_tuple(table->vals[0], table->tupdesc, value, isnull);
    return TupleDescAttr(table->tupdesc, 0)->atttypid;
}

/* Counts and single-key RETURNING need the name as well as the value.
 * Both are borrowed only until the reader frees the tuple table. */
Oid pldotnet_GetSingleCell(SPITupleTable *table, Datum *value, bool *isnull, char **name) {
    if (table->numvals != 1 || table->tupdesc->natts != 1) return InvalidOid;
    *name = NameStr(TupleDescAttr(table->tupdesc, 0)->attname);
    return pldotnet_GetScalar(table, value, isnull);
}

void pldotnet_GetRows(SPITupleTable *table, int first, int count, Datum *values, bool *nulls) {
    TupleDesc desc = table->tupdesc;

    for (int i = 0; i < count; ++i) {
        heap_deform_tuple(table->vals[first + i], desc, values, nulls);
        values += desc->natts;
        nulls += desc->natts;
    }
}

void pldotnet_FreeTable(SPITupleTable *table) { SPI_freetuptable(table); }

/* One extra nesting level around a whole EF SaveChanges. Keep the token
 * and all ErrorData in the parent context until C# has handled the result. */
typedef struct SpiSaveScope {
    MemoryContext caller;
    ResourceOwner owner;
} SpiSaveScope;

void *pldotnet_SPIBeginSave(ErrorData **error) {
    SpiSaveScope *scope = palloc(sizeof(*scope));

    scope->caller = CurrentMemoryContext;
    scope->owner = CurrentResourceOwner;
    *error = NULL;
    PG_TRY();
    {
        BeginInternalSubTransaction(NULL);
    }
    PG_CATCH();
    {
        MemoryContextSwitchTo(scope->caller);
        *error = CopyErrorData();
        FlushErrorState();
        CurrentResourceOwner = scope->owner;
    }
    PG_END_TRY();
    return scope;
}

void pldotnet_SPIEndSave(void *token, bool success, ErrorData **error) {
    SpiSaveScope *scope = token;

    *error = NULL;
    PG_TRY();
    {
        if (success)
            ReleaseCurrentSubTransaction();
        else
            RollbackAndReleaseCurrentSubTransaction();
    }
    PG_CATCH();
    {
        MemoryContextSwitchTo(scope->caller);
        *error = CopyErrorData();
        FlushErrorState();
        if (success)
            RollbackAndReleaseCurrentSubTransaction();
    }
    PG_END_TRY();
    MemoryContextSwitchTo(scope->caller);
    CurrentResourceOwner = scope->owner;
    pfree(scope);
}
