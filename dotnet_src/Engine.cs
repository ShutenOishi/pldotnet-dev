// PL/.NET (pldotnet) - PostgreSQL support for .NET C# and F# as
//                      procedural languages (PL)
//
//
// Copyright (c) 2023 Brick Abode
//
// This code is subject to the terms of the PostgreSQL License.
// The full text of the license can be found in the LICENSE file
// at the top level of the pldotnet repository.
//
// Engine.cs - pldotnet assembly compiler and runner
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using PlDotNET.Common;
using PlDotNET.Handler;

namespace PlDotNET
{
    public delegate int UserMethod(ReadOnlySpan<nint> arguments, nint output, ulong callId, int mode, ReadOnlySpan<bool> nulls);

    public struct CachedFunction
    {
        public string UserHandlerSourceCode;
        public string UserFunctionSourceCode;
        public string FunctionName;
        public UserMethod UserProcedure;
        public AssemblyLoadContext UserAssemblyLoadContext;
    }

    public struct CachedTrigger
    {
        public string UserHandlerSourceCode;
        public string UserFunctionSourceCode;
        public string FunctionName;
        public Func<IntPtr, IntPtr, string, string, string, string, int, string, string, string[], int> UserProcedure;
        public AssemblyLoadContext UserAssemblyLoadContext;
    }

    public static class Engine
    {
        public static bool AlwaysNullable = false;

        public static bool PrintSourceCode = false;

        public static IDictionary<uint, CachedFunction> FuncBuiltCodeDict = new Dictionary<uint, CachedFunction>();
        public static IDictionary<uint, CachedTrigger> TrigBuiltCodeDict = new Dictionary<uint, CachedTrigger>();

        internal static readonly string AssemblyDirectory = Path.GetDirectoryName(typeof(Engine).Assembly.Location)!;

        private static readonly Regex AssemblySpec = new (
            @"^([^\r\n]+\.dll):([\w.]+)!(\w+)$", RegexOptions.CultureInvariant);

        internal static readonly Lazy<string[]> ReferencePaths = new(CreateReferencePaths);

        private static readonly Lazy<PortableExecutableReference[]> CompilerReferences =
            new(() => ReferencePaths.Value.Select(p => MetadataReference.CreateFromFile(p)).ToArray());

        public delegate int DelInitialize(IntPtr path);

        // hostfxr can canonicalize the managed directory independently of
        // PostgreSQL. Use the native module path supplied by the backend.
        public static int Initialize(IntPtr path)
        {
            try
            {
                string? file = OperatingSystem.IsWindows()
                    ? Marshal.PtrToStringUni(path) : Marshal.PtrToStringUTF8(path);
                if (file == null || !Path.IsPathFullyQualified(file) || !NativeLibrary.TryLoad(file, out var native))
                    return 1;

                IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath) =>
                    name == "pldotnet" ? native : IntPtr.Zero;
                NativeLibrary.SetDllImportResolver(typeof(Elog).Assembly, Resolve);
                NativeLibrary.SetDllImportResolver(typeof(OutputResult).Assembly, Resolve);
                return 0;
            }
            catch (Exception)
            {
                // Never let an exception escape a reverse P/Invoke.
                return 1;
            }
        }

        public unsafe delegate int DelCompileUserFunction(
            uint functionId,
            IntPtr name,
            uint returnType,
            [MarshalAs(UnmanagedType.I1)] bool retset,
            [MarshalAs(UnmanagedType.I1)] bool is_trigger,
            IntPtr paramNames,
            uint* paramTypes,
            byte* paramModes,
            int num_output_values,
            IntPtr body,
            [MarshalAs(UnmanagedType.I1)] bool supportNullInput, IntPtr cacheRoot);

        public delegate int DelPrepareHandler(uint id, [MarshalAs(UnmanagedType.I1)] bool trigger);

        // Request JIT for the wrapper without invoking the function, model
        // builders, iterators or static methods supplied by the application.
        public static int PrepareHandler(uint id, bool trigger)
        {
            try
            {
                Delegate handler = trigger ? TrigBuiltCodeDict[id].UserProcedure : FuncBuiltCodeDict[id].UserProcedure;
                RuntimeHelpers.PrepareMethod(handler.Method.MethodHandle);
                return 0;
            }
            catch (Exception e)
            {
                return Spi.Report(e);
            }
        }

        public unsafe delegate int DelRunUserFunction(
            uint functionId,
            ulong call_id,
            int call_mode,
            void* arguments,
            int num_arguments,
            byte* nullmap,
            IntPtr output);

        public unsafe delegate int DelRunUserTFunction (
            uint functionId,
            int call_mode,
            IntPtr old_row_result,
            IntPtr new_row_result,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string triggerName,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string triggerWhen,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string triggerLevel,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string triggerEvent,
            int relationId,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string tableName,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string tableSchema,
            IntPtr arguments,
            int nargs);

        public delegate void DelUnloadAssemblies(uint functionId);

        private static Assembly Compile(uint id, string function, string handler, bool fromDll,
            AssemblyLoadContext context, IntPtr cacheRoot)
        {
            byte[]? dll = null;
            if (fromDll)
            {
                string name = function[..function.LastIndexOf(':')];
                if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]*\.dll\z"))
                    throw new ArgumentException("Use a DLL filename installed in the assemblies directory.");
                string file = Path.Combine(AssemblyDirectory, "assemblies", name);
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("Assembly links are not supported.");
                dll = File.ReadAllBytes(file);
                context.LoadFromStream(new MemoryStream(dll, writable: false));
            }

            var cache = AssemblyCache.Open(cacheRoot, id, function, handler, dll);
            using var cached = cache?.Read();
            if (cached != null) return context.LoadFromStream(cached);

            using var image = Emit(id, function, handler, dll);
            cache?.Write(image);
            return context.LoadFromStream(image);
        }

        private static MemoryStream Emit(uint id, string function, string handler, byte[]? dll)
        {
            // Keep parsing, metadata references and Roslyn emit off the hit path.
            var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
            var compilationOptions = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release, allowUnsafe: true);
            var compilation = CSharpCompilation.Create($"UserHandler_{id}",
                [CSharpSyntaxTree.ParseText(handler, parseOptions, "handler.cs")],
                CompilerReferences.Value, compilationOptions);
            if (dll != null)
            {
                compilation = compilation.AddReferences(MetadataReference.CreateFromStream(new MemoryStream(dll)));
            }
            else
            {
                compilation = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(function, parseOptions, "function.cs"));
            }

            var image = new MemoryStream();
            var result = compilation.Emit(image);
            if (!result.Success)
            {
                var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(10);
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            }

            image.Position = 0;
            return image;
        }

        /// <summary>
        /// This function is called called from C code and tries to create and
        /// compile the dynamic code using Roslyn. It also saves the
        /// CachedFunction in FuncBuiltCodeDict so that any compiled code can
        /// be called by the user function ID.
        /// This function returns 0 if all the codes were compiled correctly.
        /// </summary>
        /// <returns>
        /// Returns 0 when the process succeeded, otherwise returns 1.
        /// </returns>
        public static unsafe int CompileUserFunction(
                uint functionId,
                IntPtr name,
                uint returnTypeId,
                [MarshalAs(UnmanagedType.I1)] bool retset,
                [MarshalAs(UnmanagedType.I1)] bool is_trigger,
                IntPtr paramNames,
                uint* paramTypes,
                byte* paramModes,
                int num_output_values,
                IntPtr body,
                [MarshalAs(UnmanagedType.I1)] bool supportNullInput, IntPtr cacheRoot)
        {
            try
            {
                return CompileCore(
                    functionId,
                    name,
                    returnTypeId,
                    retset,
                    is_trigger,
                    paramNames,
                    paramTypes,
                    paramModes,
                    num_output_values,
                    body,
                    supportNullInput, cacheRoot);
            }
            catch (Exception e)
            {
                Elog.Warning($"PL/.NET compilation failed: {e.GetType().Name}: {e.Message}");
                return 1;
            }
        }

        private static T Bind<T>(Assembly assembly, string method) where T : Delegate =>
            assembly.GetType("PlDotNET.UserSpace.UserHandler", throwOnError: true)!
                .GetMethod(method, BindingFlags.Public | BindingFlags.Static)!.CreateDelegate<T>();

        public static unsafe int RunUserTFunction(
            uint functionId,
            int call_mode,
            IntPtr old_row_result,
            IntPtr new_row_result,
            string triggerName,
            string triggerWhen,
            string triggerLevel,
            string triggerEvent,
            int relationId,
            string tableName,
            string tableSchema,
            IntPtr arguments,
            int nargs)
        {
            if (!Engine.TrigBuiltCodeDict.TryGetValue(functionId, out CachedTrigger cachedT))
            {
                Elog.Warning($"PL.NET could not find the user trigger (ID: {functionId})");
                return (int)ReturnMode.Error;
            }

            try
            {
                string[] argumentArray = new string[nargs];

                for (int i = 0; i < nargs; i++)
                {
                    argumentArray[i] = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(arguments, i * IntPtr.Size))!;
                }

                using var session = new Spi.Session();
                var retval = cachedT.UserProcedure(
                        old_row_result,
                        new_row_result,
                        triggerName,
                        triggerWhen,
                        triggerLevel,
                        triggerEvent,
                        relationId,
                        tableName,
                        tableSchema,
                        argumentArray);

                return retval;
            }
            catch (Exception e)
            {
                return Spi.Report(e);
            }
        }

        /// <summary>
        /// This function is called called from C code and tries to get the
        /// cached function by the function id. If the cached functions is not
        /// found, an error message is reported. Otherwise, it calls the
        /// function compiled by Roslyn.
        /// </summary>
        /// <returns>
        /// Returns ReturnMode
        /// </returns>
        public static unsafe int RunUserFunction(uint functionId, ulong call_id, int call_mode, void* arguments, int num_arguments, byte* nullmap, IntPtr output)
        {
            if (FuncBuiltCodeDict.TryGetValue(functionId, out var cached))
            {
                try
                {
                    // Both spans borrow the native argument frame only for this call.
                    ReadOnlySpan<nint> args = new(arguments, num_arguments);
                    ReadOnlySpan<bool> nulls = nullmap != null
                        ? new ReadOnlySpan<bool>(nullmap, num_arguments)
                        : AlwaysNullable ? new bool[num_arguments] : [];
                    using var session = new Spi.Session();
                    return cached.UserProcedure(args, output, call_id, call_mode, nulls);
                }
                catch (Exception e)
                {
                    return Spi.Report(e);
                }
            }

            Elog.Warning($"PL.NET could not find the user function (ID: {functionId})");
            return (int)ReturnMode.Error;
        }

        /// <summary>
        /// Unloads the assemblies of a specific function.
        /// </summary>
        public static void UnloadAssemblies(uint functionId)
        {
            if (!FuncBuiltCodeDict.ContainsKey(functionId))
            {
                Elog.Warning($"PL.NET could not find the generated function to unload its assemblies (ID: {functionId})");
                return;
            }

            FuncBuiltCodeDict[functionId].UserAssemblyLoadContext.Unload();
            FuncBuiltCodeDict.Remove(functionId);
        }

        /// <summary>
        /// Checks if PL.NET supports all the PostgreSQL types of the SQL user function.
        /// </summary>
        /// <returns>
        /// Returns true if all types are supported.
        /// </returns>
        public static bool CheckSupportedTypes(uint returnTypeId, uint[] paramTypes)
        {
            List<string> unsupportedTypes = new ();

            if ((OID)returnTypeId == OID.TRIGGEROID)
            {
                return true;
            }

            if (!(DatumConversion.ArrayTypes.ContainsKey((OID)returnTypeId) || DatumConversion.SupportedTypesStr.ContainsKey((OID)returnTypeId)))
            {
                unsupportedTypes.Add($"{(OID)returnTypeId}");
            }

            foreach (var paramType in paramTypes)
            {
                if (!(DatumConversion.ArrayTypes.ContainsKey((OID)paramType) || DatumConversion.SupportedTypesStr.ContainsKey((OID)paramType)))
                {
                    unsupportedTypes.Add($"{(OID)paramType}");
                }
            }

            if (unsupportedTypes.Count == 0)
            {
                return true;
            }

            // Give a helpful error message
            unsupportedTypes = unsupportedTypes.Distinct().ToList();

            var sb = new System.Text.StringBuilder();

            for (int i = 0, length = unsupportedTypes.Count; i < length; i++)
            {
                sb.AppendLine($"PL.NET does not support the PostgreSQL {unsupportedTypes[i]} type.");
            }

            sb.AppendLine("Please contact Brick Abode to inquire about adding support. <winning@brickabode.com>");
            Elog.Warning("\n" + sb.ToString());

            return false;
        }

        /// <summary>
        /// Checks if the user provides a valid Assembly.
        /// </summary>
        /// <returns>
        /// Returns true if the user provides a valid assembly, that is, 'UserAssembly.dll:UserNamespace.UserClass!FunctionName'.
        /// </returns>
        public static bool ValidateUserAssembly(string code) => AssemblySpec.IsMatch(code);

        /// <summary>
        /// Checks if the user provides a valid Assembly. If so, modify the arguments with the assembly path, namespace and class names, and the method name.
        /// </summary>
        /// <returns>
        /// Returns true if the user provides a valid assembly, that is, 'UserAssembly.dll:UserNamespace.UserClass!FunctionName'.
        /// </returns>
        public static bool GetInformationFromUserAssembly(string code, ref string assemblyPath, ref string namespaceAndClass, ref string methodName)
        {
            Match match = AssemblySpec.Match(code);
            if (!match.Success)
            {
                return false;
            }

            assemblyPath = match.Groups[1].Value;
            namespaceAndClass = match.Groups[2].Value;
            methodName = match.Groups[3].Value;
            return true;
        }

        // These immutable references are shared by all functions in a backend.
        private static string[] CreateReferencePaths()
        {
            var trustedAssembliesPathsArray = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
            List<string> trustedAssembliesPaths = new ();
            trustedAssembliesPaths.AddRange(trustedAssembliesPathsArray);
            trustedAssembliesPaths.Add(typeof(OutputResult).Assembly.Location);
            trustedAssembliesPaths.Add(typeof(Elog).Assembly.Location);
            trustedAssembliesPaths.Add(typeof(NullLoggerFactory).Assembly.Location);
            trustedAssembliesPaths.Add(typeof(NpgsqlCommand).Assembly.Location);
            string[] efAssemblies =
            [
                "Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Abstractions",
                "Microsoft.EntityFrameworkCore.Relational", "Npgsql.EntityFrameworkCore.PostgreSQL",
                "Microsoft.Extensions.DependencyInjection.Abstractions",
                "Microsoft.Extensions.Options", "Microsoft.Extensions.Caching.Abstractions",
            ];
            trustedAssembliesPaths.AddRange(efAssemblies.Select(n => Path.Combine(AssemblyDirectory, n + ".dll")).Where(File.Exists));

            var neededAssemblies = new[]
            {
                "System.Buffers",
                "System.Collections",
                "System.Collections.Generic",
                "System.ComponentModel.Primitives",
                "System.ComponentModel.TypeConverter",
                "System.Console",
                "System.Core",
                "System.Data",
                "System.Data.Common",
                "System.Data.SqlClient",
                "System.Diagnostics",
                "System.Diagnostics.CodeAnalysis",
                "System.Globalization",
                "System.Linq",
                "System.Linq.Expressions",
                "System.ComponentModel.Annotations",
                "System.Diagnostics.Process",
                "System.Threading",
                "System.Threading.Tasks",
                "System.Net.NetworkInformation",
                "System.Net.Primitives",
                "System.Private.CoreLib",
                "System.Runtime",
                "System.Text",
                "System.Text.Unicode",
                "Microsoft.Extensions.Logging.Abstractions",
                "Microsoft.CSharp",
                "Npgsql",
                "PlDotNET.Handlers",
                "PlDotNET.Common",
            };

            return trustedAssembliesPaths
                .Where(p => neededAssemblies.Contains(Path.GetFileNameWithoutExtension(p)) || efAssemblies.Contains(Path.GetFileNameWithoutExtension(p)))
                .Distinct()
                .ToArray();
        }

        private static unsafe int CompileCore(
                uint functionId,
                IntPtr name,
                uint returnTypeId,
                bool retset,
                bool is_trigger,
                IntPtr paramNames,
                uint* paramTypes,
                byte* paramModes,
                int num_output_values,
                IntPtr body,
                bool supportNullInput, IntPtr cacheRoot)
        {
            // User function Data
            string funcName = Marshal.PtrToStringUTF8(name)!;
            string? auxParameters = Marshal.PtrToStringUTF8(paramNames);
            string[] paramNameArray = auxParameters?.Split(' ') ?? [];
            uint[] paramTypeArray = new ReadOnlySpan<uint>(paramTypes, paramNameArray.Length).ToArray();
            string funcBody = Marshal.PtrToStringUTF8(body)!;
            byte[] paramModeArray = paramModes == null ? [] : new ReadOnlySpan<byte>(paramModes, paramNameArray.Length).ToArray();

            // Check if PL.NET supports all the PostgreSQL types of the user function
            if (!CheckSupportedTypes(returnTypeId, paramTypeArray))
            {
                Elog.Warning($"Unsupported return type: {returnTypeId}");
                return 1;
            }

            // Check if the user provides an assembly with the user function
            // The syntax for that is 'UserAssembly.dll:UserNamespace.UserClass!FunctionName'
            bool useUserAssembly = ValidateUserAssembly(funcBody);

            // The pldotnet creates a UserHandler for each function/trigger/procedure.
            // The UserHandler is responsible for getting data out of postgres and
            // converting it to the dotnet/NPGSQL form for inputs to the function, and
            // then performing the reverse procedure for the function's outputs.
            // If the source code for the function(etc) is passed from SQL, then
            // pldotnet also creates the UserFunction, which wraps that code in
            // the necessary template for it to be compiled. Alternatively,
            // if a DLL is passed, then pldotnet simply links to that DLL
            // and does not create a UserFunction.
            string userFunctionCode = string.Empty, userHandlerCode = string.Empty;

            try
            {
                var dcg = new CSharpCodeGenerator(
                            funcName,
                            returnTypeId,
                            retset,
                            is_trigger,
                            paramNameArray,
                            paramTypeArray,
                            paramModeArray,
                            num_output_values,
                            funcBody,
                            supportNullInput || Engine.AlwaysNullable);

                // Create the UserFunction source code if the user does not provide an assembly
                // If it is using an already built assembly, the source code is the assembly path in the required format
                userFunctionCode = useUserAssembly ? funcBody : dcg.BuildUserFunctionSourceCode();

                // Generate the UserHandler code
                userHandlerCode = dcg.BuildUserHandlerSourceCode();
            }
            catch (Exception e)
            {
                Elog.Warning($"{e.GetType().Name}: {e.Message}");
                return 1;
            }

            // Check if the user function exists in .NET context
            if (Engine.FuncBuiltCodeDict.TryGetValue(functionId, out CachedFunction cached))
            {
                // check PL.NET needs to recompile the source codes
                if (cached.UserHandlerSourceCode == userHandlerCode && cached.UserFunctionSourceCode == userFunctionCode && !useUserAssembly)
                {
                    return 0;
                }

                FuncBuiltCodeDict[functionId].UserAssemblyLoadContext.Unload();
                FuncBuiltCodeDict.Remove(functionId);
            }

            // Check if the user trigger exists in .NET context
            if (Engine.TrigBuiltCodeDict.TryGetValue(functionId, out CachedTrigger cachedT))
            {
                // check PL.NET needs to recompile the source codes
                if (cachedT.UserHandlerSourceCode == userHandlerCode && cachedT.UserFunctionSourceCode == userFunctionCode && !useUserAssembly)
                {
                    return 0;
                }

                TrigBuiltCodeDict[functionId].UserAssemblyLoadContext.Unload();
                TrigBuiltCodeDict.Remove(functionId);
            }

            var userAlc = new AssemblyLoadContext($"UserFunction_{functionId}", isCollectible: true);
            userAlc.Resolving += (_, dependency) =>
                AssemblyLoadContext.GetLoadContext(typeof(Engine).Assembly)!.LoadFromAssemblyName(dependency);
            try
            {
                Assembly userHandlerAssembly = Compile(functionId, userFunctionCode, userHandlerCode, useUserAssembly, userAlc, cacheRoot);
                if (is_trigger)
                {
                    // Create the CachedTFunction to keep the function information
                    CachedTrigger newCachedTFunction = new ()
                    {
                        UserFunctionSourceCode = userFunctionCode,
                        UserHandlerSourceCode = userHandlerCode,
                        FunctionName = funcName,
                        UserAssemblyLoadContext = userAlc,
                        UserProcedure = Bind<Func<IntPtr, IntPtr, string, string, string, string, int, string, string, string[], int>>(userHandlerAssembly, "CallUserTrigger"),
                    };

                    // Add the CachedTFunction in the dictionary where the key is the function Id
                    Engine.TrigBuiltCodeDict.Add(functionId, newCachedTFunction);
                }
                else
                {
                    // Create the CachedFunction to keep the function information
                    CachedFunction newCachedFunction = new ()
                    {
                        UserFunctionSourceCode = userFunctionCode,
                        UserHandlerSourceCode = userHandlerCode,
                        FunctionName = funcName,
                        UserAssemblyLoadContext = userAlc,
                        UserProcedure = Bind<UserMethod>(userHandlerAssembly, "CallUserFunction"),
                    };

                    // Add the CachedFunction in the dictionary where the key is the function Id
                    Engine.FuncBuiltCodeDict.Add(functionId, newCachedFunction);
                }

            }
            catch
            {
                userAlc.Unload();
                throw;
            }
            return 0;
        }
    }
}
