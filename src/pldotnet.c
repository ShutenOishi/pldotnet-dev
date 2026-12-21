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

int pldotnet_max_cached_functions;

PG_MODULE_MAGIC;

PGDLLEXPORT void _PG_init(void);

void _PG_init(void) {
    HASHCTL ctl = {0};

    pldotnet_SetDotNetMethods();
    DefineCustomIntVariable("pldotnet.max_spi_rows",
        "Maximum rows buffered per SPI statement.", NULL, &pldotnet_max_spi_rows,
        100000, 1, 10000000, PGC_SUSET, 0, NULL, NULL, NULL);
    DefineCustomIntVariable("pldotnet.max_cached_functions",
        "Maximum distinct compiled function OIDs in a backend.", NULL,
        &pldotnet_max_cached_functions, 1024, 1, 100000, PGC_SUSET, 0, NULL, NULL, NULL);

    ctl.keysize = sizeof(Oid);
    ctl.entrysize = sizeof(pldotnet_CacheEntry);
    procedures = hash_create("pldotnet functions", 32, &ctl,
                             HASH_ELEM | HASH_BLOBS);
}
