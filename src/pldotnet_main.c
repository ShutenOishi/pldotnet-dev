/*
 * PL/.NET (pldotnet) - PostgreSQL support for .NET C# and F# as
 *             procedural languages (PL)
 *
 *
 * Copyright (c) 2023 Brick Abode
 *
 * This code is subject to the terms of the PostgreSQL License.
 * The full text of the license can be found in the LICENSE file
 * at the top level of the pldotnet repository.
 *
 * pldotnet_main.c
 *
 */

#include "pldotnet_main.h"
#include "pldotnet_spi.h"
#include <access/xact.h>
#include <catalog/pg_namespace_d.h>
#include <commands/proclang.h>
#include <lib/stringinfo.h>
#include <utils/acl.h>
#include <utils/regproc.h>
#include <utils/resowner.h>
#include <utils/tuplestore.h>

#define ASSERT(x)                                                        \
    if (!(x)) {                                                          \
        elog(ERROR, "%s:%d: FAILED ASSERTION! " #x, __FILE__, __LINE__); \
    }
#define ERETURN(...)          \
    elog(ERROR, __VA_ARGS__); \
    return (Datum)0;

/*
 * Exported functions
 */
PG_FUNCTION_INFO_V1(plcsharp_call_handler);
PG_FUNCTION_INFO_V1(plcsharp_inline_handler);
PG_FUNCTION_INFO_V1(plcsharp_validator);
PG_FUNCTION_INFO_V1(plcsharp_warmup);

#define MAX_WARMUP_TARGETS 64
static int (CORECLR_DELEGATE_CALLTYPE *prepare_handler)(Oid, bool);

/*
 * START: declaring variables
 */

HTAB *procedures = NULL;

compile_user_fn compile_user_function = NULL;
unload_assemblies_fn unload_assemblies = NULL;
run_user_fn run_user_function = NULL;
run_user_tg_fn run_user_trigger = NULL;

// Give each SRF instance a distinct id
static uint64_t global_srf_id = 0;

/*
 * END: declaring variables
 */

/**
 * @brief The main handler function, which receives an additional bool argument
 * to deal with both normal and inline calls.
 *
 * @param fcinfo The standard parameter list for fmgr-compatible functions.
 * @param is_inline Wether the function is inline or not.
 * @return The datum that can be stored in a PostgreSQL table.
 */
static Datum pldotnet_generic_handler(FunctionCallInfo fcinfo, bool is_inline);

/**
 * @brief The validator function will inspect the function body for syntactical
 * correctness, but it can also look at other properties of the function,
 * for example if the language cannot handle certain argument types.
 * This functions calls the C# function to create and compile the user function
 * into .NET Framework.
 *
 * @param fcinfo The standard parameter list for fmgr-compatible functions.
 * @return a void datum.
 */
static Datum pldotnet_validator(FunctionCallInfo fcinfo);

/**
 * @brief This function executes a trigger function.
 *
 * @param fcinfo The standard parameter list for fmgr-compatible functions.
 * @param desc The tuple description.
 * @return The datum that can be stored in a PostgreSQL table.
 */
static Datum pldotnet_execute_trigger(
    const FunctionCallInfo fcinfo,
    pldotnet_UserFunctionDeclaration *function_decl);

/* Keep the catalog tuple pinned only while populating the declaration.
 * The cache identifies a compiled function by OID, xmin and tuple ID. */
static Datum pldotnet_CompileAndRunUserFunction(const FunctionCallInfo fcinfo,
                                                bool is_inline);

/**
 * @brief Populate a call-local declaration, compiling on cache miss.
 *
 * @param oid the function ID.
 * @param fcinfo
 * @param proc
 * @param is_inline whether it is a inline function or not
 * @param validation whether the function should be validated.
 * @param decl Zero-initialized by the caller.
 */
static void pldotnet_GetFunctionDecl(
    Oid oid, FunctionCallInfo fcinfo, HeapTuple proc, bool is_inline,
    bool validation, pldotnet_UserFunctionDeclaration *decl);

/**
 * @brief This function tries to build a valid pldotnet_UserFunctionDeclaration.
 * It searchs for information on PG SysCache and it stores the required data
 * into the call-local declaration used by the compiler.
 *
 * @param oid the function ID.
 * @param fcinfo
 * @param proc
 * @param is_inline whether it is a inline function or not.
 * @param validation whether the function should be validated.
 * @param function_decl the struct that contains all the function information
 * @return true it it succeeds.
 * @return false otherwise.
 */
static bool pldotnet_BuildFunctionDecl(
    Oid oid, FunctionCallInfo fcinfo, HeapTuple proc, bool is_inline,
    bool validation, pldotnet_UserFunctionDeclaration *function_decl);

/**
 * @brief Set the function information to the pldotnet_GetSourceCode object
 * if the function is not null.
 *
 * @param fcinfo the function information
 * @param proc
 * @param procst
 * @param is_inline whether the functions is inline
 * @param validation whetter the function should be validated
 * @param user_function_decl the struct that stores the function information
 * @return true if the process was successful
 * @return false if the source code could not be obtained
 */
static bool pldotnet_GetSourceCode(
    FunctionCallInfo fcinfo, HeapTuple proc, Form_pg_proc procst,
    bool is_inline, bool validation,
    pldotnet_UserFunctionDeclaration *user_function_decl);

/**
 * @brief Calls the CompileUserFunction function from the .NET environment.
 * Thus, this function will generate and dynamically compile the user code,
 * which is defined through the "declaration" argument.
 *
 * @param declaration The object that contains the user's function information.
 * Raises a SQL error on failure after control returns to PostgreSQL.
 */
static void pldotnet_CompileUserFunction(
    pldotnet_UserFunctionDeclaration *declaration, bool is_inline);

/**
 * @brief Returns the function body as a char*.
 *
 * @param proc
 * @param procst
 * @return const char* the function body.
 */
static const char *pldotnet_GetFunctionBody(HeapTuple proc,
                                            Form_pg_proc procst);

/**
 * @brief Returns the SQL parameter names as a space-separated, nul-terminated
 * const char*.
 *
 * @param proc the HeapTuple object.
 * @param procst the Form_pg_proc object.
 * @return space-separated, nul-terminated `const char*` of the SQL parameters.
 */
static char *pldotnet_GetSqlParamsName(char **names, int input_names);

/**
 * @brief Retuns the Postgres Heap.
 *
 * @param oid the function ID.
 * @return HeapTuple
 */
static HeapTuple pldotnet_GetPostgresHeapTuple(Oid oid);

/**
 * @brief Calls the ReleaseSysCache function from utils/syscache.h.
 *
 * @param proc the HeapTuple object
 */
static void pldotnet_ReleasePostgresHeapTuple(HeapTuple proc);

/*
 * START: implementing functions
 */

int pldotnet_GetResultLength(pldotnet_Result *output) { return output->length; }

int pldotnet_GetResult(pldotnet_Result *output, int offset, Datum *value,
                       bool *is_null, Oid *oid) {
    if (offset < 0 || (size_t) offset >= output->length) {
        elog(ERROR, "offset(%d) >= output->length(%zu) in pldotnet_GetResult",
             offset, output->length);
        return -1;
    }
    *value = output->values[offset];
    *is_null = output->nulls[offset];
    *oid = output->oids[offset];
    return 0;
}

/* Set the result to datum/is_null, or top-level is_null if offset == -1 */
/* Returns 0 on success */
int pldotnet_SetResult(pldotnet_Result *output, int offset, Datum value,
                       bool is_null, Oid oid) {
    if (offset < -1 || (offset >= 0 && (size_t) offset >= output->length)) {
        elog(WARNING, "offset(%d) >= output->length(%zu) in pldotnet_SetResult",
             offset, output->length);
        return -1;  // unreached
    }
    if (offset == -1) {
        output->is_null = is_null;
    } else {
        output->values[offset] = value;
        output->nulls[offset] = is_null;
        output->oids[offset] = oid;
        output->updated[offset] = 1;
    }
    return 0;
}

static void free_result_arrays(pldotnet_Result *r) {
    if (r->length > 1) {
        pfree(r->values);
        pfree(r->nulls);
        pfree(r->oids);
        pfree(r->updated);
    }
}

/* Managed record handlers can resize an initially single-slot result. */
void pldotnet_ResizeResult(pldotnet_Result *r, size_t length) {
    if (!r) elog(ERROR, "Can't resize a null pldotnet_Result");
    free_result_arrays(r);
    r->length = length;
    r->is_null = false;
    if (length <= 1) {
        r->value = 0;
        r->null = false;
        r->oid = InvalidOid;
        r->changed = false;
        r->values = &r->value;
        r->nulls = &r->null;
        r->oids = &r->oid;
        r->updated = &r->changed;
    } else {
        r->values = palloc0_array(Datum, length);
        r->nulls = palloc0_array(bool, length);
        r->oids = palloc0_array(Oid, length);
        r->updated = palloc0_array(bool, length);
    }
}

Datum plcsharp_call_handler(PG_FUNCTION_ARGS) {
    return pldotnet_generic_handler(fcinfo, false);
}

Datum plcsharp_inline_handler(PG_FUNCTION_ARGS) {
    Datum result = pldotnet_generic_handler(fcinfo, true);
    unload_assemblies(fcinfo->flinfo->fn_oid);
    return result;
}

Datum plcsharp_validator(PG_FUNCTION_ARGS) {
    return pldotnet_validator(fcinfo);
}

void pldotnet_SetDotNetMethods(void) {
    char directory[MAXPGPATH];
    char module[MAXPGPATH];
    initialize_engine_fn initialize;
    char library[MAXPGPATH];
    dotnet_loader loader;

    SNPRINTF(directory, sizeof(directory), "%s/pldotnet-managed", pkglib_path);
    loader = pldotnet_LoadRuntime(directory, library);

#define BIND(name) pldotnet_BindMethod(loader, library, "PlDotNET.Engine, PlDotNET", \
                                       #name, "PlDotNET.Engine+Del" #name ", PlDotNET")
    SNPRINTF(module, sizeof(module), "%s/pldotnet" DLSUFFIX, pkglib_path);
    initialize = (initialize_engine_fn)BIND(Initialize);
    if (initialize(pldotnet_HostString(module)) != 0)
        ereport(ERROR, (errcode(ERRCODE_OBJECT_NOT_IN_PREREQUISITE_STATE),
                        errmsg("pldotnet: cannot register managed imports for %s", module),
                        errhint("Check that the native module and pldotnet-managed directories come from the same build. Reconnect after deployment.")));
    compile_user_function = (compile_user_fn)BIND(CompileUserFunction);
    run_user_function = (run_user_fn)BIND(RunUserFunction);
    run_user_trigger = (run_user_tg_fn)BIND(RunUserTFunction);
    unload_assemblies = (unload_assemblies_fn)BIND(UnloadAssemblies);
    prepare_handler = (int (CORECLR_DELEGATE_CALLTYPE *)(Oid, bool))BIND(PrepareHandler);
#undef BIND
}

void pldotnet_Elog(int level, char *message) { elog(level, "%s", message); }

static Datum pldotnet_generic_handler(FunctionCallInfo fcinfo, bool is_inline) {
    MemoryContext caller = CurrentMemoryContext;
    Datum retval;
    bool nonatomic = fcinfo->context && IsA(fcinfo->context, CallContext) &&
                     !castNode(CallContext, fcinfo->context)->atomic;

    pldotnet_InitBackend();
    if (SPI_connect_ext(nonatomic ? SPI_OPT_NONATOMIC : 0) != SPI_OK_CONNECT)
        elog(ERROR, "SPI_connect failed");

    /* Result datums and rewritten trigger tuples must survive SPI_finish. */
    MemoryContextSwitchTo(caller);
    retval = pldotnet_CompileAndRunUserFunction(fcinfo, is_inline);
    if (SPI_finish() != SPI_OK_FINISH) elog(ERROR, "SPI_finish failed");
    return retval;
}

static Datum pldotnet_validator(FunctionCallInfo fcinfo) {
    Oid funcoid = PG_GETARG_OID(0);
    HeapTuple proc;
    pldotnet_UserFunctionDeclaration decl = {0};

    if (!CheckFunctionValidatorAccess(fcinfo->flinfo->fn_oid, funcoid) ||
        !check_function_bodies)
        PG_RETURN_VOID();

    pldotnet_InitBackend();
    proc = pldotnet_GetPostgresHeapTuple(funcoid);
    pldotnet_GetFunctionDecl(funcoid, fcinfo, proc, false, true, &decl);
    pldotnet_ReleasePostgresHeapTuple(proc);
    PG_RETURN_VOID();
}

/* Use the normal pg_proc version check, including after CREATE OR REPLACE
 * and rollback. No SQL arguments are constructed and no routine is invoked. */
static void warm_function(Oid oid) {
    HeapTuple proc = pldotnet_GetPostgresHeapTuple(oid);
    Form_pg_proc form = (Form_pg_proc)GETSTRUCT(proc);
    pldotnet_UserFunctionDeclaration decl = {0};

#if PG_VERSION_NUM >= 160000
    if (object_aclcheck(ProcedureRelationId, oid, GetUserId(), ACL_EXECUTE) != ACLCHECK_OK ||
        object_aclcheck(NamespaceRelationId, form->pronamespace, GetUserId(), ACL_USAGE) != ACLCHECK_OK)
#else
    if (pg_proc_aclcheck(oid, GetUserId(), ACL_EXECUTE) != ACLCHECK_OK ||
        pg_namespace_aclcheck(form->pronamespace, GetUserId(), ACL_USAGE) != ACLCHECK_OK)
#endif
        ereport(ERROR, (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                        errmsg("warmup requires USAGE on the schema and EXECUTE on the routine"),
                        errhint("Check both grants for the role that opens the physical connection.")));
    if (form->prolang != get_language_oid("plcsharp", false))
        ereport(ERROR, (errcode(ERRCODE_WRONG_OBJECT_TYPE),
                        errmsg("warmup target is not a PL/C# routine"),
                        errhint("Check the schema and input argument types of the requested overload.")));
    if (!superuser_arg(form->proowner))
        ereport(ERROR, (errcode(ERRCODE_INSUFFICIENT_PRIVILEGE),
                        errmsg("warmup requires a superuser-owned PL/C# routine")));
    pldotnet_GetFunctionDecl(oid, NULL, proc, false, false, &decl);
    pldotnet_CheckManagedResult(prepare_handler(oid, form->prorettype == TRIGGEROID));
    ReleaseSysCache(proc);
}

/* Session startup has no outer query error handler. Give runtime startup
 * and each target independent resource owners and memory contexts. */
static bool try_warmup(Oid oid, const char *signature, bool runtime) {
    MemoryContext caller = CurrentMemoryContext;
    ResourceOwner owner = CurrentResourceOwner;
    int nesting = GetCurrentTransactionNestLevel();
    volatile bool ok = false;

    PG_TRY();
    {
        BeginInternalSubTransaction(NULL);
        if (runtime)
            pldotnet_InitBackend();
        else if (signature)
            warm_function(DatumGetObjectId(DirectFunctionCall1(regprocedurein,
                                                              CStringGetDatum(signature))));
        else
            warm_function(oid);
        ReleaseCurrentSubTransaction();
        ok = true;
    }
    PG_CATCH();
    {
        ErrorData *err;
        const char *target;

        MemoryContextSwitchTo(caller);
        err = CopyErrorData();
        FlushErrorState();
        if (GetCurrentTransactionNestLevel() > nesting)
            RollbackAndReleaseCurrentSubTransaction();
        MemoryContextSwitchTo(caller);
        CurrentResourceOwner = owner;
        if (err->sqlerrcode == ERRCODE_QUERY_CANCELED ||
            err->sqlerrcode == ERRCODE_ADMIN_SHUTDOWN)
            ReThrowError(err);
        /* Identify the overload for SQL and bulk warmup, but do not
         * expand a denied or missing OID into a catalog name. */
        if (runtime)
            target = "runtime";
        else if (signature)
            target = signature;
        else if (err->sqlerrcode == ERRCODE_WRONG_OBJECT_TYPE ||
                 err->sqlerrcode == ERRCODE_INVALID_FUNCTION_DEFINITION ||
                 err->sqlerrcode == ERRCODE_PROGRAM_LIMIT_EXCEEDED)
            target = psprintf("function OID %u (%s)", oid, format_procedure_qualified(oid));
        else
            target = psprintf("function OID %u", oid);
        ereport(WARNING, (errcode(err->sqlerrcode),
                          errmsg("PL/C# warmup skipped %s: %s", target, err->message),
                          err->detail ? errdetail_internal("%s", err->detail) : 0,
                          err->hint ? errhint("%s", err->hint) : 0));
        FreeErrorData(err);
    }
    PG_END_TRY();
    MemoryContextSwitchTo(caller);
    CurrentResourceOwner = owner;
    return ok;
}

void pldotnet_SessionWarmup(const char *targets) {
    char *list, *item;
    int count = 0;

    if (!try_warmup(InvalidOid, NULL, true) || !targets || !*targets)
        return;
    list = pstrdup(targets);
    item = list;
    while (item) {
        char *end, *trim;

        item += strspn(item, "; \t\r\n\f\v");
        if (!*item) break;
        if (++count > MAX_WARMUP_TARGETS) {
            ereport(WARNING, (errcode(ERRCODE_PROGRAM_LIMIT_EXCEEDED),
                              errmsg("PL/C# session warmup limited to %d entries", MAX_WARMUP_TARGETS),
                              errhint("Use additional calls to pldotnet.plcsharp_warmup after login.")));
            break;
        }
        /* Skip pairs of quotes, including adjacent pairs around an escaped
         * quote. Let regprocedurein diagnose invalid identifiers. */
        for (end = item; *end && *end != ';'; ++end) {
            if (*end == '"') {
                char *close = strchr(end + 1, '"');
                if (close) end = close;
            }
        }
        trim = end;
        while (trim > item && strchr(" \t\r\n\f\v", trim[-1])) --trim;
        if (*end) *end++ = '\0';
        else end = NULL;
        *trim = '\0';
        try_warmup(InvalidOid, item, false);
        item = end;
    }
    pfree(list);
}

Datum plcsharp_warmup(PG_FUNCTION_ARGS) {
    ArrayType *targets;
    Datum *entries;
    bool *nulls;
    int n, ready = 0;

    pldotnet_InitBackend();
    if (PG_ARGISNULL(0)) PG_RETURN_INT32(0);
    targets = PG_GETARG_ARRAYTYPE_P(0);
    if (ArrayGetNItems(ARR_NDIM(targets), ARR_DIMS(targets)) > MAX_WARMUP_TARGETS)
        ereport(ERROR, (errcode(ERRCODE_PROGRAM_LIMIT_EXCEEDED),
                        errmsg("PL/C# warmup accepts at most %d entries", MAX_WARMUP_TARGETS),
                        errhint("Split the array into smaller groups. NULL elements count toward the limit.")));
    deconstruct_array(targets, REGPROCEDUREOID, sizeof(Oid), true, TYPALIGN_INT,
                      &entries, &nulls, &n);
    for (int i = 0; i < n; ++i) {
        if (!nulls[i] && try_warmup(DatumGetObjectId(entries[i]), NULL, false))
            ++ready;
    }
    PG_RETURN_INT32(ready);
}

static void srf_MemoryContextCallback(void *cbdp) {
    // tells dotnet to free the IEnumerator for the SRF from its cache
    cb_data *cbd = (cb_data *)cbdp;
    int res;

    res = run_user_function(cbd->functionId, cbd->call_id, CALL_SRF_CLEANUP,
                            NULL, 0, NULL, NULL);
    if (res != RETURN_SRF_DONE) {
        elog(WARNING,
             "Unexpected SRF cleanup result %d for function %u on call " UINT64_FORMAT, res,
             cbd->functionId, cbd->call_id);
    }
}

/* Turns a result to a record datum.  Does not check for null. */
static Datum result_to_record(TupleDesc desc, pldotnet_Result *result,
                              bool do_copy) {
    // Turns a pldotnet_Result into a composite, checking the OID as we go
    HeapTuple tuple;
    Datum output_datum;
    Form_pg_attribute attr;

    if (desc->natts != result->length)
        elog(ERROR, "pldotnet: wrong number of record fields");

    // confirm that we produced the correct kind of objects
    for (int i = 0; i < result->length; i++) {
        if (desc) {
            attr = TupleDescAttr(desc, i);
            if (!result->nulls[i] && result->oids[i] != attr->atttypid) {
                elog(ERROR,
                     "Type mismatch on RECORD:  "
                     "psql OID(%d) != pldotnet OID(%d) (Slot %d)",
                     result->oids[i], attr->atttypid, i);
                return (Datum)0;
            }
        }
    }

    // create and return the Datum
    tuple = heap_form_tuple(desc, result->values, result->nulls);
    if (do_copy) {
        output_datum = heap_copy_tuple_as_datum(tuple, desc);
        heap_freetuple(tuple);
    } else {
        output_datum = PointerGetDatum(tuple);
    }
    return output_datum;
}

static void result_FromTuple(pldotnet_Result *result, HeapTuple tuple,
                             TupleDesc desc, bool include_generated) {
    int i, nelems = desc->natts;
    Datum datum;
    bool is_null;

    pldotnet_ResizeResult(result, nelems);

    for (i = 0; i < nelems; i++) {
        Form_pg_attribute attr;

        attr = TupleDescAttr(desc, i);

        result->nulls[i] = true;
        if (attr->attisdropped) continue;
        if (attr->attgenerated && (!include_generated))
            continue; /* don't include unless requested */

        datum = heap_getattr(tuple, i + 1, desc, &is_null);

        result->values[i] = datum;
        result->nulls[i] = is_null;
        result->oids[i] = attr->atttypid;
        result->updated[i] = false;
    }
}

static Datum pldotnet_execute_trigger(
    const FunctionCallInfo fcinfo,
    pldotnet_UserFunctionDeclaration *function_decl) {
    TriggerData *tdata = (TriggerData *)fcinfo->context;
    TupleDesc rel_descr = RelationGetDescr(tdata->tg_relation);
    int i, retval, nargs = tdata->tg_trigger->tgnargs;
    char *triggerName = tdata->tg_trigger->tgname;
    char *triggerWhen;
    char *triggerLevel;
    char *triggerEvent;
    int relationId = tdata->tg_relation->rd_id;
    char *tableName = SPI_getrelname(tdata->tg_relation);
    char *tableSchema = SPI_getnspname(tdata->tg_relation);
    char **arguments;
    Datum rv = 0;
    pldotnet_Result old_result = {0}, new_result = {0};
    pldotnet_Result *old_row = NULL;
    pldotnet_Result *new_row = NULL;

    // set triggerWhen
    if (TRIGGER_FIRED_BEFORE(tdata->tg_event))
        triggerWhen = "BEFORE";
    else if (TRIGGER_FIRED_AFTER(tdata->tg_event))
        triggerWhen = "AFTER";
    else if (TRIGGER_FIRED_INSTEAD(tdata->tg_event))
        triggerWhen = "INSTEAD OF";
    else
        elog(ERROR, "unrecognized WHEN tg_event: %u", tdata->tg_event);

    // set triggerEvent
    if (TRIGGER_FIRED_BY_INSERT(tdata->tg_event))
        triggerEvent = "INSERT";
    else if (TRIGGER_FIRED_BY_DELETE(tdata->tg_event))
        triggerEvent = "DELETE";
    else if (TRIGGER_FIRED_BY_UPDATE(tdata->tg_event))
        triggerEvent = "UPDATE";
    else if (TRIGGER_FIRED_BY_TRUNCATE(tdata->tg_event))
        triggerEvent = "TRUNCATE";
    else
        elog(ERROR, "unrecognized OP tg_event: %u", tdata->tg_event);

    // set triggerLevel
    if (TRIGGER_FIRED_FOR_ROW(tdata->tg_event))
        triggerLevel = "ROW";
    else if (TRIGGER_FIRED_FOR_STATEMENT(tdata->tg_event))
        triggerLevel = "STATEMENT";
    else
        elog(ERROR, "unrecognized LEVEL tg_event: %u", tdata->tg_event);

    // set arguments
    arguments = NULL;
    if (nargs) {
        arguments = palloc_array(char *, nargs);
        for (i = 0; i < nargs; i++) {
            arguments[i] = tdata->tg_trigger->tgargs[i];
        }
    }

    // Generate rows, excluding generated columns before a write.
    if (TRIGGER_FIRED_FOR_ROW(tdata->tg_event)) {
        if (TRIGGER_FIRED_BY_INSERT(tdata->tg_event)) {
            new_row = &new_result;
            result_FromTuple(new_row, tdata->tg_trigtuple, rel_descr,
                             !TRIGGER_FIRED_BEFORE(tdata->tg_event));
        } else if (TRIGGER_FIRED_BY_DELETE(tdata->tg_event)) {
            old_row = &old_result;
            result_FromTuple(old_row, tdata->tg_trigtuple, rel_descr, true);
        } else if (TRIGGER_FIRED_BY_UPDATE(tdata->tg_event)) {
            old_row = &old_result;
            new_row = &new_result;
            result_FromTuple(old_row, tdata->tg_trigtuple, rel_descr, true);
            result_FromTuple(new_row, tdata->tg_newtuple, rel_descr,
                             !TRIGGER_FIRED_BEFORE(tdata->tg_event));
        } else {
            elog(ERROR, "Don't understand trigger fire condition; is not "
                        "insert/update/delete");
        }
    }

    retval = run_user_trigger(function_decl->func_oid, CALL_TRIGGER, old_row,
                              new_row, triggerName, triggerWhen, triggerLevel,
                              triggerEvent, relationId, tableName, tableSchema,
                              arguments, nargs);
    pldotnet_CheckManagedResult(retval);

    if (retval == RETURN_NORMAL) {
        // On NORMAL, we return the original tuple
        if ((TRIGGER_FIRED_BY_INSERT(tdata->tg_event)) ||
            (TRIGGER_FIRED_BY_DELETE(tdata->tg_event))) {
            rv = PointerGetDatum(tdata->tg_trigtuple);
        } else if (TRIGGER_FIRED_BY_UPDATE(tdata->tg_event)) {
            rv = PointerGetDatum(tdata->tg_newtuple);
        } else {  // Not sure what this is, so be safe and skip it
            elog(WARNING, "Unrecognized trigger FIRED_BY: %x", tdata->tg_event);
            rv = 0;  // NULL
        }
    } else if (retval == RETURN_TRIGGER_SKIP) {
        rv = 0;  // NULL
    } else if (retval == RETURN_TRIGGER_MODIFY) {
        if ((TRIGGER_FIRED_BY_INSERT(tdata->tg_event) ||
             TRIGGER_FIRED_BY_UPDATE(tdata->tg_event)) &&
            TRIGGER_FIRED_FOR_ROW(tdata->tg_event)) {
            if (TRIGGER_FIRED_AFTER(tdata->tg_event)) {
                elog(WARNING, "Ignoring modification to row on AFTER trigger");
            } else {
                rv = result_to_record(RelationGetDescr(tdata->tg_relation),
                                      new_row, false);
            }
        } else {
            elog(WARNING,
                 "Trigger returned MODIFY on a %s/%s trigger, not allowed; "
                 "ignoring.",
                 triggerLevel, triggerWhen);
            rv = 0;  // NULL
        }
    } else if (retval == RETURN_ERROR) {
        /* Preserve the original PL/.NET warning and NULL trigger result. */
        elog(WARNING, "Error encountered in trigger function; returning NULL");
        rv = 0;
    } else {
        elog(ERROR, "Got unrecognized return value from trigger: %d", retval);
    }

    pfree(tableName);
    pfree(tableSchema);
    free_result_arrays(&old_result);
    free_result_arrays(&new_result);

    return rv;
}

/* The managed spans borrow these slots only until the delegate returns.
 * CALL_SRF_NEXT resumes an enumerator and never needs the inputs again. */
static int invoke_with_arguments(FunctionCallInfo fcinfo,
                                 const pldotnet_UserFunctionDeclaration *decl,
                                 uint64 call_id, CallType mode, pldotnet_Result *output) {
    Datum local_args[8];
    bool local_nulls[lengthof(local_args)];
    int count = decl->num_input_args;
    bool small = count <= (int)lengthof(local_args);
    Datum *args = small ? local_args : palloc_array(Datum, count);
    bool *nulls = NULL;
    int retval;

    if (decl->support_null_input)
        nulls = small ? local_nulls : palloc_array(bool, count);
    for (int i = 0; i < count; ++i) {
        args[i] = PG_GETARG_DATUM(i);
        if (nulls) nulls[i] = PG_ARGISNULL(i);
    }
    retval = run_user_function(decl->func_oid, call_id, mode, args, count, nulls, output);
    pldotnet_CheckManagedResult(retval);
    if (!small) {
        pfree(args);
        if (nulls) pfree(nulls);
    }
    return retval;
}

/* FROM already consumes the whole SRF. Let PostgreSQL's tuplestore handle
 * work_mem and spilling, with a short-lived allocation context per batch.
 * SELECT-list calls stay value-per-call, including early LIMIT and cleanup. */
#define SRF_BATCH_SLOTS 256
typedef struct SrfBatch {
    Datum *values;
    bool *nulls;
    int capacity;
    int used;
    int width;
    Oid *types;
} SrfBatch;

static Datum materialize_srf(FunctionCallInfo fcinfo,
                             const pldotnet_UserFunctionDeclaration *decl,
                             pldotnet_Result *output) {
    ReturnSetInfo *rs = (ReturnSetInfo *)fcinfo->resultinfo;
    MemoryContext caller = CurrentMemoryContext;
    MemoryContext iterator, scratch;
    cb_data *cb;
    Datum values[SRF_BATCH_SLOTS];
    bool nulls[lengthof(values)];
    int width = rs->expectedDesc->natts;
    Oid types[SRF_BATCH_SLOTS];
    SrfBatch batch = {values, nulls, SRF_BATCH_SLOTS / width, 0, width, types};
    int status;

    /* An anonymous record can have a different column list on every call.
     * Its generated handler must validate each non-null field before use. */
    for (int i = 0; i < width; ++i)
        types[i] = TupleDescAttr(rs->expectedDesc, i)->atttypid;
    InitMaterializedSRF(fcinfo, MAT_SRF_USE_EXPECTED_DESC);
    iterator = AllocSetContextCreate(caller, "PL/C# iterator", ALLOCSET_SMALL_SIZES);
    MemoryContextSwitchTo(iterator);
    cb = palloc0(sizeof(*cb));
    cb->cb_record.arg = cb;
    cb->cb_record.func = srf_MemoryContextCallback;
    cb->functionId = decl->func_oid;
    cb->call_id = ++global_srf_id;
    MemoryContextRegisterResetCallback(iterator, &cb->cb_record);
    status = invoke_with_arguments(fcinfo, decl, cb->call_id, CALL_SRF_FIRST, output);
    if (status != RETURN_SRF_NEXT)
        elog(ERROR, "pldotnet: cannot initialize SRF");

    scratch = AllocSetContextCreate(iterator, "PL/C# batch", ALLOCSET_SMALL_SIZES);
    MemoryContextSwitchTo(scratch);
    do {
        batch.used = 0;
        status = run_user_function(decl->func_oid, cb->call_id, CALL_SRF_BATCH,
                                   NULL, 0, NULL, &batch);
        pldotnet_CheckManagedResult(status);
        if ((status != RETURN_SRF_NEXT && status != RETURN_SRF_DONE) ||
            batch.used < 0 || batch.used > batch.capacity ||
            (batch.used == 0 && status == RETURN_SRF_NEXT))
            elog(ERROR, "pldotnet: invalid SRF batch");
        for (int i = 0; i < batch.used; ++i)
            tuplestore_putvalues(rs->setResult, rs->setDesc, &values[i * width], &nulls[i * width]);
        MemoryContextReset(scratch);
    } while (status == RETURN_SRF_NEXT);

    MemoryContextSwitchTo(caller);
    MemoryContextDelete(iterator);
    PG_RETURN_NULL();
}

static Datum pldotnet_CompileAndRunUserFunction(const FunctionCallInfo fcinfo,
                                                bool is_inline) {
    HeapTuple proc;
    TupleDesc desc;
    Form_pg_proc procst;
    pldotnet_UserFunctionDeclaration decl = {0};
    int num_output_values = -1, retval;
    bool retset, rettuple, is_trigger;
    Oid resultTypeId = 0;
    int result_type = -1;
    pldotnet_Result result = {0};
    pldotnet_Result *output = &result;

    // set up initial data
    proc = pldotnet_GetPostgresHeapTuple(fcinfo->flinfo->fn_oid);
    procst = (Form_pg_proc)GETSTRUCT(proc);
    resultTypeId = procst->prorettype;

    retset = procst->proretset;
    rettuple = type_is_rowtype(resultTypeId);
    is_trigger = (procst->prorettype == TRIGGEROID);

    pldotnet_GetFunctionDecl(fcinfo->flinfo->fn_oid, fcinfo, proc, is_inline, false, &decl);

    pldotnet_ReleasePostgresHeapTuple(proc);

    // Juggle normal versus OUT/INOUT versus RECORD argument counts.
    // Reminder: (num_output_values==0) means it's a normal return;
    // we still need one entry in the pldotnet_Result in that case.
    num_output_values = decl.num_output_values;
    if (num_output_values < 0) {
        ERETURN("[pldotnet]: Got negative num_output_values");
    } else if (num_output_values == 0) {
        // special encoding for normal return type
        num_output_values = 1;
    }

    desc = NULL;
    if (rettuple) {
        result_type = get_call_result_type(fcinfo, &resultTypeId, &desc);
        // shamessly stolen from pltcl; thanks, guys!
        switch (result_type) {
            case TYPEFUNC_COMPOSITE:
                /* success */
                break;
            case TYPEFUNC_COMPOSITE_DOMAIN:
                break;
            case TYPEFUNC_RECORD:
                /* failed to determine actual type of RECORD */
                ereport(ERROR,
                        (errcode(ERRCODE_FEATURE_NOT_SUPPORTED),
                         errmsg("function returning record called in context "
                                "that cannot accept type record")));
                return (0);  // unreached
            default:
                /* result type isn't composite? */
                elog(ERROR, "return type must be a row type");
                return (0);  // unreached
        }

        if (desc == NULL) {
            elog(ERROR,
                 "Should return tuple type, but on result type %d, didn't get "
                 "TupleDesc",
                 result_type);
            return (0);  // unreached
        }
    }

    /****************************************/

    // Sanity checks
    if (retset && is_trigger) {
        // impossible in SQL
        ERETURN("Function cannot be a trigger and return a set.");
    }
    if (NULL == run_user_function) {
        ERETURN("[pldotnet]: Could not load RunUserFunction");
    }

    // Special handling for triggers
    if (is_trigger)
        return pldotnet_execute_trigger(fcinfo, &decl);

    pldotnet_ResizeResult(output, num_output_values);

    // Handle Set Returning Function
    if (retset) {
        // This function returns a set, so give it special handling here.
        FuncCallContext *funcctx;
        ReturnSetInfo *rs = (ReturnSetInfo *)fcinfo->resultinfo;

        if (rs && IsA(rs, ReturnSetInfo) && (rs->allowedModes & SFRM_Materialize) &&
            (rs->allowedModes & SFRM_Materialize_Preferred) && rs->expectedDesc) {
            int width = rs->expectedDesc->natts;

            /* Keep the buffer bounded by cells. A TABLE declaration fixes
             * every output OID, so check its row type once per invocation. */
            if ((!rettuple && resultTypeId != VOIDOID && decl.num_output_values <= 1 &&
                 width == 1 && TupleDescAttr(rs->expectedDesc, 0)->atttypid == resultTypeId) ||
                (result_type == TYPEFUNC_COMPOSITE && width > 0 && width <= SRF_BATCH_SLOTS &&
                 (decl.num_output_values == 0 || decl.num_output_values == width) &&
#if PG_VERSION_NUM >= 170000
                 equalRowTypes(desc, rs->expectedDesc)))
#else
                 /* A stricter check may fall back to value-per-call. */
                 equalTupleDescs(desc, rs->expectedDesc)))
#endif
                return materialize_srf(fcinfo, &decl, output);
        }

        // The first time we're called, we need to perform setup here and in
        // dotnet
        if (SRF_IS_FIRSTCALL()) {
            cb_data *cbd;

            funcctx = SRF_FIRSTCALL_INIT();
            funcctx->user_fctx =
                (void *)++global_srf_id;  // This tells the UserHandler where to
                                          // find the enumerator in the cache

            // create and register the callback for garbage collection
            cbd = MemoryContextAllocZero(funcctx->multi_call_memory_ctx, sizeof(*cbd));
            cbd->cb_record.arg = cbd;
            cbd->cb_record.func = srf_MemoryContextCallback;
            cbd->functionId = decl.func_oid;
            cbd->call_id = (uint64_t)funcctx->user_fctx;
            MemoryContextRegisterResetCallback(funcctx->multi_call_memory_ctx, &cbd->cb_record);

            // call the user function with CALL_SRF_FIRST, which performs setup
            retval = invoke_with_arguments(fcinfo, &decl, (uint64)funcctx->user_fctx,
                                           CALL_SRF_FIRST, output);

            if (retval == RETURN_ERROR) elog(ERROR, "pldotnet: SRF initialization failed");
            if (retval == RETURN_SRF_DONE) {
                elog(WARNING, "SRF finished before it started");
                SRF_RETURN_DONE(funcctx);
            }
        }

        funcctx = SRF_PERCALL_SETUP();

        // call the user function with CALL_SRF_NEXT to get the next value
        retval = run_user_function(decl.func_oid,
                                   (uint64_t)funcctx->user_fctx, CALL_SRF_NEXT,
                                   NULL,  // only needed on first call
                                   0,     // only needed on first call
                                   NULL,  // only needed on first call
                                   (void *)output);
        pldotnet_CheckManagedResult(retval);

        if (retval == RETURN_SRF_DONE) SRF_RETURN_DONE(funcctx);

        if (output->is_null) {
            // `output->is_null` should probably go away in this new world
            SRF_RETURN_NEXT_NULL(funcctx);
        } else if ((output->length == 1) && (output->nulls[0] == true)) {
            SRF_RETURN_NEXT_NULL(funcctx);
        } else if (retval == RETURN_SRF_NEXT) {
            // handle RECORD versus normal
            if ((result_type == TYPEFUNC_COMPOSITE) ||
                (result_type == TYPEFUNC_RECORD) ||
                (decl.num_output_values > 1)) {
                // the UserHandler created a record, so we just return it
                if (!desc) {
                    elog(ERROR, "Cannot process record without desc.");
                }  // paranoid at this point
                SRF_RETURN_NEXT(funcctx, result_to_record(desc, output, true));
            } else if ((decl.num_output_values == 0) ||
                       (decl.num_output_values == 1)) {
                // 0: normal return value; 1: single output-argument value
                SRF_RETURN_NEXT(funcctx, output->values[0]);
            }
        }

        // error handler
        elog(ERROR, "Unrecognized return value from user function: %d",
             retval);
        SRF_RETURN_DONE(funcctx);
    }

    // Not a `retset`, so do a normal call/return
    retval = invoke_with_arguments(fcinfo, &decl, 0, CALL_NORMAL, output);

    if (retval == RETURN_QUERY)
        return pldotnet_QueryScalar(fcinfo, TextDatumGetCString(output->values[0]), resultTypeId);

    if (retval != RETURN_NORMAL) {
        ERETURN("Unknown error(return=%d): PL.NET function \"%s\".", retval,
                NameStr(decl.func_name));
    }

    // handle RECORD versus normal
    if (output->is_null) {
        fcinfo->isnull = true;
        return (Datum)0;
    } else if ((output->length == 1) && (output->nulls[0] == true)) {
        fcinfo->isnull = true;
        return (Datum)0;
    } else if ((result_type == TYPEFUNC_COMPOSITE) ||
               (result_type == TYPEFUNC_RECORD) ||
               (decl.num_output_values > 1)) {
        // the UserHandler created a record, so we just return it
        if (!desc) {
            elog(ERROR, "Cannot process record without desc.");
        }  // paranoid at this point
        return result_to_record(desc, output, true);
    } else if ((decl.num_output_values == 0) ||
               (decl.num_output_values == 1)) {
        // 0: normal return value; 1: single output-argument value
        return output->values[0];
    }

    // error handler
    ERETURN("Unrecognized return type (%d) on %d outputs, function \"%s\".",
            result_type, decl.num_output_values,
            NameStr(decl.func_name));
}

static void pldotnet_GetFunctionDecl(
    Oid oid, FunctionCallInfo fcinfo, HeapTuple proc, bool is_inline,
    bool validation, pldotnet_UserFunctionDeclaration *decl) {
    Form_pg_proc procst = (Form_pg_proc) GETSTRUCT(proc);
    TransactionId xmin = HeapTupleHeaderGetRawXmin(proc->t_data);
    pldotnet_CacheEntry *entry = hash_search(procedures, &oid, HASH_FIND, NULL);

    /* A CREATE OR REPLACE in another session (or a rollback here) can
     * change pg_proc without changing the OID. */
    if (!is_inline && !validation && entry && entry->xmin == xmin &&
        ItemPointerEquals(&entry->tid, &proc->t_self)) {
        decl->func_oid = oid;
        decl->func_name = procst->proname;
        decl->num_input_args = procst->pronargs;
        decl->num_output_values = entry->num_output_values;
        decl->support_null_input = !procst->proisstrict;
        return;
    }

    /* Never evict a running function or an active SRF iterator. */
    if (!entry && !is_inline &&
        hash_get_num_entries(procedures) >= pldotnet_max_cached_functions)
        ereport(ERROR, (errcode(ERRCODE_PROGRAM_LIMIT_EXCEEDED),
                        errmsg("PL/C# function cache is full"),
                        errhint("Reconnect or increase pldotnet.max_cached_functions.")));
    if (entry) hash_search(procedures, &oid, HASH_REMOVE, NULL);
    if (!pldotnet_BuildFunctionDecl(oid, fcinfo, proc, is_inline, validation, decl))
        elog(ERROR, "pldotnet: failed to compile function %u", oid);

    if (!is_inline) {
        entry = hash_search(procedures, &oid, HASH_ENTER, NULL);
        entry->xmin = xmin;
        entry->tid = proc->t_self;
        entry->num_output_values = decl->num_output_values;
    }
}

static bool pldotnet_BuildFunctionDecl(
    Oid oid, FunctionCallInfo fcinfo, HeapTuple proc, bool is_inline,
    bool validation, pldotnet_UserFunctionDeclaration *function_decl) {
    Form_pg_proc procst = (Form_pg_proc)GETSTRUCT(proc);

    if (NULL == function_decl)
        elog(ERROR, "[pldotnet]: Invalid argument, function_decl is null");

    /* save some basic data */
    function_decl->func_oid = (uint32_t)oid;
    function_decl->support_null_input = procst->proisstrict ? false : true;
    function_decl->func_ret_type = procst->prorettype;

    if (!pldotnet_GetSourceCode(fcinfo, proc, procst, is_inline, validation,
                                function_decl)) {
        elog(ERROR, "[pldotnet]: Could not obtain the source code");
        return false;
    }

    pldotnet_CompileUserFunction(function_decl, is_inline);
    return true;
}

static bool pldotnet_GetSourceCode(
    FunctionCallInfo fcinfo, HeapTuple proc, Form_pg_proc procst,
    bool is_inline, bool validation,
    pldotnet_UserFunctionDeclaration *user_function_decl) {
    // Populates the pldotnet_UserFunctionDeclaration
    int i, args_total, args_in = 0, args_out = 0;
    Oid *types;
    char **names;
    char *modes;
    char *input_names;

    /* DO passes one internal InlineCodeBlock to the language handler.
     * It is not a parameter of the generated C# method. */
    if (is_inline) {
        namestrcpy(&user_function_decl->func_name, "plcsharp_inline_block");
        user_function_decl->func_ret_type = VOIDOID;
        user_function_decl->func_body =
            ((InlineCodeBlock *)DatumGetPointer(PG_GETARG_DATUM(0)))
                ->source_text;
        return true;
    }

    args_total = get_func_arg_info(proc, &types, &names, &modes);
    input_names = args_total ? pldotnet_GetSqlParamsName(names, args_total) : NULL;

    if (!modes) {
        modes = palloc_array(char, args_total);
        for (i = 0; i < args_total; i++) {
            modes[i] = PROARGMODE_IN;
        }
        args_in = args_total;
        args_out = 0;
    } else {
        for (i = 0; i < args_total; i++) {
            // First, we check for illegal modes
            if (modes[i] == PROARGMODE_VARIADIC)
                ereport(ERROR, (errcode(ERRCODE_INVALID_FUNCTION_DEFINITION),
                                errmsg("PL/C# function \"%s\" cannot use a VARIADIC parameter",
                                       NameStr(procst->proname)),
                                errhint("Declare an ordinary array parameter and pass an array.")));
            if ((modes[i] != PROARGMODE_IN) && (modes[i] != PROARGMODE_INOUT) &&
                (modes[i] != PROARGMODE_OUT) &&
                (modes[i] != PROARGMODE_TABLE)) {
                elog(ERROR, "Illegal argument number %d, '%s', found: type %c",
                     i, names ? names[i] : "", modes[i]);

                return false;
            }

            // Second, we count the input and output arguments.
            // Branches are for losers.
            args_in += (modes[i] == PROARGMODE_IN);
            args_in += (modes[i] == PROARGMODE_INOUT);
            args_out += (modes[i] == PROARGMODE_OUT);
            args_out += (modes[i] == PROARGMODE_INOUT);
            args_out += (modes[i] == PROARGMODE_TABLE);
        }
    }

    user_function_decl->func_name = procst->proname;
    user_function_decl->func_ret_type = procst->prorettype;
    user_function_decl->func_param_names = input_names;
    user_function_decl->func_param_types = types;
    user_function_decl->func_param_modes = modes;
    // This will be 0 for a normal function; we handle that in
    // pldotnet_CompileUserFunction
    user_function_decl->num_args = args_total;
    user_function_decl->num_input_args = args_in;
    user_function_decl->num_output_values = args_out;
    user_function_decl->func_body = pldotnet_GetFunctionBody(proc, procst);
    user_function_decl->retset = procst->proretset;
    user_function_decl->is_trigger = (procst->prorettype == TRIGGEROID);

    return true;
}

static HeapTuple pldotnet_GetPostgresHeapTuple(Oid oid) {
    HeapTuple proc = SearchSysCache1(PROCOID, ObjectIdGetDatum(oid));
    if (!HeapTupleIsValid(proc))
        ereport(ERROR, (errcode(ERRCODE_UNDEFINED_FUNCTION),
                        errmsg("function with OID %u does not exist", oid)));
    return proc;
}

static inline void pldotnet_ReleasePostgresHeapTuple(HeapTuple proc) {
    ReleaseSysCache(proc);
}

static void pldotnet_CompileUserFunction(
    pldotnet_UserFunctionDeclaration *declaration, bool is_inline) {
    // Our C# code understands "num_output_values == 0"
    int num_output_values = (int)declaration->num_output_values;
    int should_be_zero;

    should_be_zero = compile_user_function(
        (Oid)declaration->func_oid, (void *)NameStr(declaration->func_name),
        (Oid)declaration->func_ret_type, declaration->retset,
        declaration->is_trigger, (void *)declaration->func_param_names,
        (Oid *)declaration->func_param_types,
        (char *)declaration->func_param_modes, num_output_values,
        (void *)declaration->func_body, declaration->support_null_input,
        pldotnet_assembly_cache && !is_inline ? pldotnet_HostString(DataDir) : NULL);

    pldotnet_CheckCompileResult(should_be_zero, NameStr(declaration->func_name));
}

static const char *pldotnet_GetFunctionBody(HeapTuple proc,
                                            Form_pg_proc procst) {
    bool isnull = false;
    Datum prosrc = SysCacheGetAttr(PROCOID, proc, Anum_pg_proc_prosrc, &isnull);
    if (isnull) elog(ERROR, "null prosrc");
    return TextDatumGetCString(prosrc);
}

// Makes a pldotnet-style array of IN/INOUT parameter names
static char *pldotnet_GetSqlParamsName(char **names, int input_names) {
    StringInfoData params;
    initStringInfo(&params);
    for (int i = 0; i < input_names; i++) {
        if (i) appendStringInfoChar(&params, ' ');
        if (names && names[i] && names[i][0]) {
            if (strpbrk(names[i], " \t\r\n\f\v"))
                ereport(ERROR,
                        (errcode(ERRCODE_INVALID_FUNCTION_DEFINITION),
                         errmsg("invalid PL/C# argument name \"%s\"", names[i]),
                         errhint("Use a C# identifier without whitespace or omit the argument name.")));
            appendStringInfoString(&params, names[i]);
        } else {
            appendStringInfo(&params, "arg%d", i + 1);
        }
    }
    return params.data;
}

char *pldotnet_GetPostgreSqlVersion(void) { return PACKAGE_VERSION; }

/*
 * END: implementing functions
 */
