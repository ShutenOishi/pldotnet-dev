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
 * pldotnet_spi.h
 *
 */

#ifndef PLDOTNET_SPI_H_
#define PLDOTNET_SPI_H_

#include <postgres.h>
#include <executor/spi.h>

/* SPI owns the tuple table. Consume and free it before leaving the handler.
 * Keep ErrorData opaque across the ABI, including on Windows (LLP64). */
extern PGDLLEXPORT SPITupleTable *pldotnet_SPIExecute(
    const char *sql, int count, Oid *types, Datum *values, const char *nulls,
    uint64 *processed, ErrorData **error);
typedef struct SpiScalar {
    Datum value;
    Oid type;
    bool isnull;
} SpiScalar;
extern PGDLLEXPORT SPITupleTable *pldotnet_SPIExecuteScalar(
    const char *sql, int count, Oid *types, Datum *values, const char *nulls,
    uint64 *processed, ErrorData **error, SpiScalar *scalar);
extern Datum pldotnet_QueryScalar(FunctionCallInfo fcinfo, const char *sql, Oid expected);
extern PGDLLEXPORT void pldotnet_SPIEndTransaction(bool commit, ErrorData **error);
extern PGDLLEXPORT const char *pldotnet_SPIError(ErrorData *error, const char **fields, int *position, int *internal_position, int *line);
extern PGDLLEXPORT void pldotnet_FreeErrorData(ErrorData *error);
extern PGDLLEXPORT int pldotnet_GetTableColumnNumber(SPITupleTable *table);
extern PGDLLEXPORT void pldotnet_GetColProps(SPITupleTable *table, Oid *types, char **names);
extern PGDLLEXPORT void pldotnet_GetRow(SPITupleTable *table, int row, Datum *values, bool *nulls);
extern PGDLLEXPORT Oid pldotnet_GetScalar(SPITupleTable *table, Datum *value, bool *isnull);
extern PGDLLEXPORT Oid pldotnet_GetSingleCell(SPITupleTable *table, Datum *value, bool *isnull, char **name);
extern PGDLLEXPORT void pldotnet_GetRows(SPITupleTable *table, int first, int count, Datum *values, bool *nulls);
extern PGDLLEXPORT void pldotnet_FreeTable(SPITupleTable *table);

extern PGDLLEXPORT void *pldotnet_SPIBeginSave(ErrorData **error);
extern PGDLLEXPORT void pldotnet_SPIEndSave(void *token, bool success, ErrorData **error);

#define PLDOTNET_PLAN_LIMIT 128
extern int pldotnet_max_spi_plans;
extern int pldotnet_max_spi_rows;
extern PGDLLEXPORT bool pldotnet_CancelPending(void);
extern PGDLLEXPORT int pldotnet_ManagedError(const char *state, const char *message);
extern void pldotnet_CheckManagedResult(int result);
extern void pldotnet_CheckCompileResult(int result, const char *name);

#endif
