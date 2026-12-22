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
 * pldotnet_hostfxr.h
 *
 */

#ifndef PLDOTNET_HOSTFXR_H_
#define PLDOTNET_HOSTFXR_H_

#include <postgres.h>
#include <coreclr_delegates.h>
#include <nethost.h>
#include <hostfxr.h>

typedef load_assembly_and_get_function_pointer_fn dotnet_loader;
typedef int(CORECLR_DELEGATE_CALLTYPE *initialize_engine_fn)(const char_t *path);
const char_t *pldotnet_HostString(const char *value);

/**
 * @brief A function pointer that references Engine.CompileUserFunction().
 *
 */
typedef int(CORECLR_DELEGATE_CALLTYPE *compile_user_fn)(
    uint32_t functionId, char *func_name, uint32_t func_ret_type, bool retset,
    bool is_trigger, char *func_param_names, uint32_t *func_param_types,
    char *param_modes, int num_output_values, char *func_body,
    bool support_null_input, const char_t *cache_root);

/**
 * @brief A function pointer that references Engine.RunUserFunction().
 *
 */
typedef int(CORECLR_DELEGATE_CALLTYPE *run_user_fn)(
    uint32_t functionId, uint64_t call_id, int call_mode, void *arguments,
    int num_arguments, bool *nullmap, void *output);

/**
 * @brief A function pointer that references Engine.RunUserTFunction().
 *
 */
typedef int(CORECLR_DELEGATE_CALLTYPE *run_user_tg_fn)(
    uint32_t functionId, int call_mode, void *old_row, void *new_row,
    char *triggerName, char *triggerWhen, char *triggerLevel,
    char *triggerOperation, int relationId, char *tableName, char *tableSchema,
    char **arguments, int nargs);

/**
 * @brief A function pointer that references Engine.UnloadAssemblies().
 *
 */
typedef void(CORECLR_DELEGATE_CALLTYPE *unload_assemblies_fn)(
    uint32_t functionId);

dotnet_loader pldotnet_LoadRuntime(const char *directory, char *library);
void *pldotnet_BindMethod(dotnet_loader loader, const char *library_path,
                          const char *type, const char *method,
                          const char *delegate_type);

#endif  // PLDOTNET_HOSTFXR_H_
