/*
 * PL/.NET (pldotnet) - PostgreSQL support for .NET C# and F# as
 *                      procedural languages (PL)
 *
 *
 * Copyright (c) 2023 Brick Abode
 *
 * This code is subject to the terms of the PostgreSQL License.
 * The full text of the license can be found in the LICENSE file
 * at the top level of the pldotnet repository.
 *
 * pldotnet.c - Postgres pldotnet extension init and deinit routines
 *
 */

#include "pldotnet_main.h"
#include "pldotnet_spi.h"
#include <access/xact.h>

int pldotnet_max_cached_functions;
static char *warmup;
bool pldotnet_assembly_cache;

PG_MODULE_MAGIC;

PGDLLEXPORT void _PG_init(void);

void _PG_init(void) {
    DefineCustomIntVariable("pldotnet.max_spi_plans",
        "Maximum kept SPI plans per backend. Zero disables reuse.", NULL,
        &pldotnet_max_spi_plans, 32, 0, PLDOTNET_PLAN_LIMIT, PGC_SUSET, 0, NULL, NULL, NULL);
    DefineCustomIntVariable("pldotnet.max_spi_rows",
        "Maximum rows buffered per SPI statement.", NULL, &pldotnet_max_spi_rows,
        100000, 1, 10000000, PGC_SUSET, 0, NULL, NULL, NULL);
    DefineCustomIntVariable("pldotnet.max_cached_functions",
        "Maximum distinct compiled function OIDs in a backend.", NULL,
        &pldotnet_max_cached_functions, 1024, 1, 100000, PGC_SUSET, 0, NULL, NULL, NULL);

    DefineCustomBoolVariable("pldotnet.assembly_cache",
        "Reuse authenticated Roslyn output across backends.", NULL,
        &pldotnet_assembly_cache, false, PGC_SUSET, 0, NULL, NULL, NULL);
    DefineCustomStringVariable("pldotnet.warmup",
        "Semicolon-separated function signatures to prepare during session preload.",
        NULL, &warmup, "", PGC_SUSET, 0, NULL, NULL, NULL);

    /* A forked backend can inherit this library. Never initialize hostfxr,
     * backend state or any managed threads during shared preload. */
    if (process_shared_preload_libraries_in_progress)
        return;
    if (IsInitProcessingMode() && IsTransactionState())
        pldotnet_SessionWarmup(warmup);
    else
        pldotnet_InitBackend();
}

void pldotnet_InitBackend(void) {
    HASHCTL ctl = {0};

    if (procedures) return;
    if (IsPostmasterEnvironment && !IsUnderPostmaster)
        elog(ERROR, "pldotnet: CLR startup requires a backend");
    pldotnet_SetDotNetMethods();
    ctl.keysize = sizeof(Oid);
    ctl.entrysize = sizeof(pldotnet_CacheEntry);
    procedures = hash_create("pldotnet functions", 32, &ctl,
                             HASH_ELEM | HASH_BLOBS);
}
