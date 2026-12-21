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
 * pldotnet_hostfxr.c
 *
 */

#include "pldotnet_hostfxr.h"

#ifdef _WIN32
#define LOAD_SYMBOL GetProcAddress
#else
#include <dlfcn.h>
#define LOAD_SYMBOL dlsym
#endif

/* hostfxr uses UTF-16 on Windows. The installation path comes from
 * PostgreSQL's native executable path, not from SQL text. */
static const char_t *host_string(const char *value) {
#ifdef _WIN32
    int length = MultiByteToWideChar(CP_ACP, 0, value, -1, NULL, 0);
    char_t *result = palloc(sizeof(char_t) * length);

    if (!length || !MultiByteToWideChar(CP_ACP, 0, value, -1, result, length))
        elog(ERROR, "pldotnet: invalid host path or method name");
    return result;
#else
    return value;
#endif
}

dotnet_loader pldotnet_LoadRuntime(const char *config_path) {
    char_t path[MAXPGPATH];
    size_t size = lengthof(path);
    hostfxr_initialize_for_runtime_config_fn initialize;
    hostfxr_get_runtime_delegate_fn get_delegate;
    hostfxr_close_fn close_context;
    hostfxr_handle context = NULL;
    void *loader = NULL;
    int rc;
#ifdef _WIN32
    HMODULE lib;
#else
    void *lib;
#endif

    rc = get_hostfxr_path(path, &size, NULL);
    if (rc != 0)
        elog(ERROR, "pldotnet: get_hostfxr_path failed (0x%x), check DOTNET_ROOT", rc);

#ifdef _WIN32
    lib = LoadLibraryW(path);
    if (!lib)
        elog(ERROR, "pldotnet: LoadLibraryW(hostfxr) failed (%lu)", GetLastError());
#else
    lib = dlopen(path, RTLD_NOW | RTLD_LOCAL);
    if (!lib) elog(ERROR, "pldotnet: dlopen(hostfxr) failed: %s", dlerror());
#endif
    initialize = (hostfxr_initialize_for_runtime_config_fn)
        LOAD_SYMBOL(lib, "hostfxr_initialize_for_runtime_config");
    get_delegate = (hostfxr_get_runtime_delegate_fn)
        LOAD_SYMBOL(lib, "hostfxr_get_runtime_delegate");
    close_context = (hostfxr_close_fn)LOAD_SYMBOL(lib, "hostfxr_close");
    if (!initialize || !get_delegate || !close_context)
        elog(ERROR, "pldotnet: hostfxr is missing a required entry point");

    rc = initialize(host_string(config_path), NULL, &context);
    if (rc < 0 || !context)
        elog(ERROR, "pldotnet: cannot initialize %s (0x%x)", config_path, rc);

    rc = get_delegate(context, hdt_load_assembly_and_get_function_pointer, &loader);
    close_context(context);
    if (rc != 0 || !loader)
        elog(ERROR, "pldotnet: cannot get .NET assembly loader (0x%x)", rc);
    return (dotnet_loader)loader;
}

void *pldotnet_BindMethod(dotnet_loader loader, const char *library_path,
                          const char *type, const char *method,
                          const char *delegate_type) {
    void *target = NULL;
    int rc = loader(host_string(library_path), host_string(type),
                    host_string(method), host_string(delegate_type), NULL, &target);

    if (rc != 0 || !target)
        elog(ERROR, "pldotnet: cannot bind %s from %s (0x%x)",
             method, library_path, rc);
    return target;
}
