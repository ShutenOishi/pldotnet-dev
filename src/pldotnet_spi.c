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
#include <access/xact.h>
#include <utils/memutils.h>
#include <utils/resowner.h>

/* A PostgreSQL ERROR must not longjmp over a managed stack frame. Roll
 * back the failed statement before returning control to a C# catch block. */
SPITupleTable *pldotnet_SPIExecute(const char *sql, int count, Oid *types,
                                   Datum *values, const char *nulls,
                                   uint64 *processed, ErrorData **error) {
    MemoryContext caller = CurrentMemoryContext;
    ResourceOwner owner = CurrentResourceOwner;
    SPITupleTable *volatile table = NULL;

    *error = NULL;
    *processed = 0;
    BeginInternalSubTransaction(NULL);
    PG_TRY();
    {
        int rc = SPI_execute_with_args(sql, count, types, values, nulls, false, 0);

        if (rc < 0)
            elog(ERROR, "SPI_execute_with_args: %s", SPI_result_code_string(rc));
        table = SPI_tuptable;
        *processed = table ? table->numvals : SPI_processed;
        ReleaseCurrentSubTransaction();
    }
    PG_CATCH();
    {
        MemoryContextSwitchTo(caller);
        *error = CopyErrorData();
        FlushErrorState();
        RollbackAndReleaseCurrentSubTransaction();
        table = NULL;
    }
    PG_END_TRY();
    MemoryContextSwitchTo(caller);
    CurrentResourceOwner = owner;
    return table;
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

const char *pldotnet_SPIError(ErrorData *error, const char **state) {
    *state = unpack_sql_state(error->sqlerrcode);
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
