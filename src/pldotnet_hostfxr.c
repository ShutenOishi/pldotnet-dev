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
#include <sys/stat.h>

#ifdef _WIN32
#define LOAD_SYMBOL GetProcAddress
#else
#include <dlfcn.h>
#define LOAD_SYMBOL dlsym
#endif

/* hostfxr uses UTF-16 on Windows. The installation path comes from
 * PostgreSQL's native executable path, not from SQL text. */
const char_t *pldotnet_HostString(const char *value) {
#ifdef _WIN32
    int length = MultiByteToWideChar(CP_ACP, 0, value, -1, NULL, 0);
    char_t *result = palloc_array(char_t, length);

    if (!length || !MultiByteToWideChar(CP_ACP, 0, value, -1, result, length))
        elog(ERROR, "pldotnet: invalid host path or method name");
    return result;
#else
    return value;
#endif
}

/* Resolve first, without starting a CLR. Only one runtime can be selected
 * per backend. Reject cross-major roll-forward even with host overrides. */
static void HOSTFXR_CALLTYPE resolved_framework(
    const struct hostfxr_resolve_frameworks_result *result, void *data) {
    if (result->resolved_count == 1 && result->unresolved_count == 0) {
        const char_t *version = result->resolved_frameworks[0].resolved_version;
        if (version && version[0] == '1' && version[1] >= '0' &&
            version[1] <= '1' && version[2] == '.')
            *(int *)data = 10 + (version[1] - '0');
    }
}

dotnet_loader pldotnet_LoadRuntime(const char *directory, char *library) {
    const char *requested = getenv("PLDOTNET_RUNTIME");
    const char_t *config = NULL;
    hostfxr_resolve_frameworks_for_runtime_config_fn resolve;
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

    if (requested && strcmp(requested, "10") && strcmp(requested, "11"))
        ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE),
                        errmsg("pldotnet: PLDOTNET_RUNTIME must be 10 or 11"),
                        errhint("Set it to an installed major or unset it in the PostgreSQL service environment, then restart the service.")));
    rc = get_hostfxr_path(path, &size, NULL);
    if (rc != 0)
        ereport(ERROR, (errcode(ERRCODE_OBJECT_NOT_IN_PREREQUISITE_STATE),
                        errmsg("pldotnet: could not locate the .NET host (0x%x)", rc),
                        errhint("Check DOTNET_ROOT and the runtime architecture in the PostgreSQL service environment.")));

#ifdef _WIN32
    lib = LoadLibraryW(path);
    if (!lib) {
        DWORD error = GetLastError();

        ereport(ERROR, (errcode(ERRCODE_OBJECT_NOT_IN_PREREQUISITE_STATE),
                        errmsg("pldotnet: LoadLibraryW(hostfxr) failed (%lu)", error),
                        errhint("Check the x64 .NET host and its dependencies in the PostgreSQL service environment.")));
    }
#else
    lib = dlopen(path, RTLD_NOW | RTLD_LOCAL);
    if (!lib) {
        const char *reason = dlerror();

        ereport(ERROR, (errcode(ERRCODE_OBJECT_NOT_IN_PREREQUISITE_STATE),
                        errmsg("pldotnet: dlopen(hostfxr) failed: %s", reason ? reason : "unknown error"),
                        errhint("Check the .NET host and its dependencies in the PostgreSQL service environment.")));
    }
#endif
    initialize = (hostfxr_initialize_for_runtime_config_fn)
        LOAD_SYMBOL(lib, "hostfxr_initialize_for_runtime_config");
    get_delegate = (hostfxr_get_runtime_delegate_fn)
        LOAD_SYMBOL(lib, "hostfxr_get_runtime_delegate");
    close_context = (hostfxr_close_fn)LOAD_SYMBOL(lib, "hostfxr_close");
    resolve = (hostfxr_resolve_frameworks_for_runtime_config_fn)
        LOAD_SYMBOL(lib, "hostfxr_resolve_frameworks_for_runtime_config");
    if (!initialize || !get_delegate || !close_context || !resolve)
        ereport(ERROR, (errcode(ERRCODE_OBJECT_NOT_IN_PREREQUISITE_STATE),
                        errmsg("pldotnet: hostfxr is missing a required entry point"),
                        errhint("Check DOTNET_ROOT and install a supported .NET host for this architecture.")));

    for (int major = 11; major >= 10; --major) {
        char filename[MAXPGPATH];
        const char_t *candidate;
        struct stat st;
        int actual = 0;

        if (requested && atoi(requested) != major)
            continue;
        if (snprintf(filename, sizeof(filename), "%s/net%d.0/PlDotNET.runtimeconfig.json",
                     directory, major) >= sizeof(filename) ||
            snprintf(library, MAXPGPATH, "%s/net%d.0/PlDotNET.dll",
                     directory, major) >= MAXPGPATH)
            elog(ERROR, "pldotnet: managed installation path too long");
        if (stat(filename, &st) != 0 || stat(library, &st) != 0)
            continue;
        candidate = pldotnet_HostString(pstrdup(filename));
        if (resolve(candidate, NULL, resolved_framework, &actual) == 0 &&
            actual == major) {
            config = candidate;
            break;
        }
    }
    if (!config)
        ereport(ERROR, (errcode(ERRCODE_OBJECT_NOT_IN_PREREQUISITE_STATE),
                        errmsg("pldotnet: no matching .NET %s runtime and managed installation in %s",
                               requested ? requested : "10/11", directory),
                        errhint("Check DOTNET_ROOT, PLDOTNET_RUNTIME and the matching net<major>.0 directory for PlDotNET.dll and PlDotNET.runtimeconfig.json.")));
    rc = initialize(config, NULL, &context);
    if (rc < 0 || !context)
        ereport(ERROR, (errcode(ERRCODE_OBJECT_NOT_IN_PREREQUISITE_STATE),
                        errmsg("pldotnet: cannot initialize %s (0x%x)", library, rc),
                        errhint("Check the matching x64 runtime, service account permissions and PlDotNET.runtimeconfig.json.")));

    rc = get_delegate(context, hdt_load_assembly_and_get_function_pointer, &loader);
    close_context(context);
    if (rc != 0 || !loader)
        ereport(ERROR, (errcode(ERRCODE_OBJECT_NOT_IN_PREREQUISITE_STATE),
                        errmsg("pldotnet: cannot get .NET assembly loader (0x%x)", rc),
                        errhint("Check the PostgreSQL service log and the selected .NET runtime installation.")));
    return (dotnet_loader)loader;
}

void *pldotnet_BindMethod(dotnet_loader loader, const char *library_path,
                          const char *type, const char *method,
                          const char *delegate_type) {
    void *target = NULL;
    int rc = loader(pldotnet_HostString(library_path), pldotnet_HostString(type),
                    pldotnet_HostString(method), pldotnet_HostString(delegate_type), NULL, &target);

    if (rc != 0 || !target)
        ereport(ERROR, (errcode(ERRCODE_OBJECT_NOT_IN_PREREQUISITE_STATE),
                        errmsg("pldotnet: cannot bind %s from %s (0x%x)", method, library_path, rc),
                        errhint("Deploy the native module and complete pldotnet-managed directories from the same build, then reconnect.")));
    return target;
}
