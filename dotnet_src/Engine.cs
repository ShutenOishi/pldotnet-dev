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
    public struct CachedFunction
    {
        public string UserHandlerSourceCode;
        public string UserFunctionSourceCode;
        public string FunctionName;
        public bool SupportNullInput;
        public Func<List<IntPtr>, IntPtr, ulong, int, bool[], int> UserProcedure;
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

        internal static readonly string AssemblyDirectory = Path.GetDirectoryName(typeof(Engine).Assembly.Location);

        private static readonly Regex AssemblySpec = new (
            @"^([^\r\n]+\.dll):([\w.]+)!(\w+)$", RegexOptions.CultureInvariant);

        private static readonly Lazy<PortableExecutableReference[]> CompilerReferences = new (CreateCompilerReferences);

        static Engine()
        {
            // Resolve P/Invokes back to the same extension that Postgres loaded.
            // On Windows the managed and native DLL names differ only in case.
            string file = OperatingSystem.IsWindows() ? "pldotnet.dll" : "pldotnet.so";
            IntPtr native = NativeLibrary.Load(Path.GetFullPath(Path.Combine(AssemblyDirectory, "..", "..", file)));
            IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path) =>
                name == "pldotnet" ? native : IntPtr.Zero;
            NativeLibrary.SetDllImportResolver(typeof(Elog).Assembly, Resolve);
            NativeLibrary.SetDllImportResolver(typeof(OutputResult).Assembly, Resolve);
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
            [MarshalAs(UnmanagedType.I1)] bool supportNullInput);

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

        /// <summary>
        /// This function compiles the dynamic code using Roslyn.
        /// </summary>
        /// <returns>
        /// Returns The response of the dynamic code compiled with Roslyn.
        /// </returns>
        public static Microsoft.CodeAnalysis.Emit.EmitResult CompileSourceCode(string sourceCode, MemoryStream memStream, string assemblyName, MemoryStream memStreamUserFunction = null)
        {
            SyntaxTree userTree = SyntaxFactory.ParseSyntaxTree(sourceCode);

            var references = new List<PortableExecutableReference>(CompilerReferences.Value);
            if (memStreamUserFunction != null)
            {
                references.Add(MetadataReference.CreateFromImage(memStreamUserFunction.ToArray()));
            }

            var compilationOptions = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithOptimizationLevel(OptimizationLevel.Release)
                .WithConcurrentBuild(true).WithAllowUnsafe(true);

            CSharpCompilation compilation = CSharpCompilation.Create(
                $"{assemblyName}.dll",
                options: compilationOptions,
                syntaxTrees: new[] { userTree },
                references: references);

            Microsoft.CodeAnalysis.Emit.EmitResult compileResult = compilation.Emit(memStream);

            if (!compileResult.Success)
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("PL/.NET C# compilation failed.");
                foreach (var diagnostic in compileResult.Diagnostics)
                {
                    sb.AppendLine(diagnostic.ToString());
                }

                Elog.Warning(sb.ToString());
            }

            return compileResult;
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
                [MarshalAs(UnmanagedType.I1)] bool supportNullInput)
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
                    supportNullInput);
            }
            catch (Exception e)
            {
                Elog.Warning($"PL/.NET compilation failed: {e.GetType().Name}: {e.Message}");
                return 1;
            }
        }

        /// <summary>
        /// This function returns a MemoryStream object which contains the Assembly for the UserFunction code.
        /// </summary>
        /// <returns>
        /// Returns a memory stream object with the compiled UserFunction code.
        /// </returns>
        public static MemoryStream CreateMemoryStreamForUserFunctionCode(uint functionId, bool useUserAssembly, string userFunctionCode)
        {
            MemoryStream memUserFunction = new ();
            if (!useUserAssembly)
            {
                var compileResultUserFunction = CompileSourceCode(userFunctionCode, memUserFunction, $"UserFunction_{functionId}");

                // Verify that the C# code for UserFunction compiled correctly
                if (!compileResultUserFunction.Success)
                {
                    throw new SystemException("PL.NET could not compile the generated C# code.");
                }
            }
            else
            {
                string userAssemblyPath = userFunctionCode[..userFunctionCode.LastIndexOf(':')];
                // Each runtime has its own administrator-maintained DLL allowlist.
                // No search path, relative components or alternate streams.
                if (!Regex.IsMatch(userAssemblyPath, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]*\.dll\z"))
                    throw new ArgumentException("Use a DLL filename installed in the assemblies directory.");
                string file = Path.Combine(AssemblyDirectory, "assemblies", userAssemblyPath);
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("Assembly links are not supported.");
                using var fs = File.OpenRead(file);
                fs.CopyTo(memUserFunction);
            }

            return memUserFunction;
        }

        /// <summary>
        /// This function returns a MemoryStream object which contains the Assembly for the UserHandler code.
        /// </summary>
        /// <returns>
        /// Returns a memory stream object with the compiled UserHandler code.
        /// </returns>
        public static MemoryStream CreateMemoryStreamForUserHandlerCode(uint functionId, string functionName, string userHandlerCode, MemoryStream assemblyToInclude)
        {
            MemoryStream memUserHandler = new ();
            var compileResultUserHandler = Engine.CompileSourceCode(userHandlerCode, memUserHandler, $"UserHandler_{functionId}", assemblyToInclude);

            // Verify that the C# code for UserHandler compiled correctly
            if (compileResultUserHandler.Success)
            {
                return memUserHandler;
            }

            throw new SystemException("PL.NET could not compile the generated C# code.");
        }

        /// <summary>
        /// It creates the Delegate function for the CallUserFunction function,
        /// which was compiled by Roslyn.
        /// </summary>
        /// <returns>
        /// Returns the Function object of the delegated CallUserFunction or Null for a failed proccess.
        /// </returns>
        public static Func<List<IntPtr>, IntPtr, ulong, int, bool[], int> GetDirectDelegate(Assembly compiledAssembly)
        {
            Type procClassType = compiledAssembly.GetType("PlDotNET.UserSpace.UserHandler");

            if (procClassType == null)
            {
                Elog.Warning($"Failed to get type PlDotNET.UserSpace.UserHandler");
                return null;
            }

            return (Func<List<IntPtr>, IntPtr, ulong, int, bool[], int>)Delegate.CreateDelegate(
                typeof(Func<List<IntPtr>, IntPtr, ulong, int, bool[], int>),
                null,
                procClassType.GetMethod("CallUserFunction"));
        }

        /// <summary>
        /// It creates the Delegate function for the CallUserTrigger function,
        /// which was compiled by Roslyn.
        /// </summary>
        /// <returns>
        /// Returns the Function object of the delegated CallUserTrigger or null for a failed proccess.
        /// </returns>
        public static Func<IntPtr, IntPtr, string, string, string, string, int, string, string, string[], int> GetDirectTDelegate(Assembly compiledAssembly)
        {
            if (compiledAssembly == null)
            {
                // Assembly is not loaded correctly
                // Add error handling or debugging information
                Elog.Error("Assembly not loaded correctly.");
                return null; // unreached
            }

            Type procClassType = compiledAssembly.GetType("PlDotNET.UserSpace.UserHandler");

            if (procClassType == null)
            {
                Elog.Error($"Failed to get type PlDotNET.UserSpace.UserHandler");
                return null; // unreached
            }

            var del = (Func<IntPtr, IntPtr, string, string, string, string, int, string, string, string[], int>)Delegate.CreateDelegate(
                    typeof(Func<IntPtr, IntPtr, string, string, string, string, int, string, string, string[], int>),
                    null,
                    procClassType.GetMethod("CallUserTrigger"));

            return del;
        }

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
                    argumentArray[i] = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(arguments, i * IntPtr.Size));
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
                Elog.Warning($"{e.GetType().Name}: {e.Message}");
                return (int)ReturnMode.Error;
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
            string argaddr = ((IntPtr)arguments).ToString("X");

            IntPtr[] argumentArray = new ReadOnlySpan<IntPtr>(arguments, num_arguments).ToArray();
            List<IntPtr> argumentList = new (argumentArray);

            if (Engine.FuncBuiltCodeDict.TryGetValue(functionId, out CachedFunction cached))
            {
                try
                {
                    bool[] isnull = new bool[argumentList.Count];
                    if (cached.SupportNullInput || Engine.AlwaysNullable)
                    {
                        for (int i = 0, nargs = isnull.Length; i < nargs; i++)
                        {
                            isnull[i] = nullmap[i] != 0;
                        }
                    }

                    using var session = new Spi.Session();
                    var retval = cached.UserProcedure(argumentList, output, call_id, call_mode, isnull);
                    return retval;
                }
                catch (Exception e)
                {
                    Elog.Warning($"{e.GetType().Name}: {e.Message}");
                    return (int)ReturnMode.Error;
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
        private static PortableExecutableReference[] CreateCompilerReferences()
        {
            var trustedAssembliesPathsArray = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator);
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
                .Select(p => MetadataReference.CreateFromFile(p))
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
                bool supportNullInput)
        {
            // User function Data
            string funcName = Marshal.PtrToStringUTF8(name);
            string auxParameters = Marshal.PtrToStringUTF8(paramNames);
            string[] paramNameArray = auxParameters == null ? Array.Empty<string>() : auxParameters.Split(" ");
            uint[] paramTypeArray = auxParameters == null ? Array.Empty<uint>() : new ReadOnlySpan<uint>(paramTypes, paramNameArray.Length).ToArray();
            string funcBody = Marshal.PtrToStringUTF8(body);
            byte[] paramModeArray = Array.Empty<byte>();

            paramModeArray = (paramModes != null) ? new ReadOnlySpan<byte>(paramModes, paramNameArray.Length).ToArray() : paramModeArray;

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
            MemoryStream memUserFunction, memUserHandler;

            try
            {
                CodeGenerator dcg = new CSharpCodeGenerator(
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

            try
            {
                // Compile the UserFunction source code, if necessary, and copy the assembly to a MemoryStream object
                memUserFunction = CreateMemoryStreamForUserFunctionCode(functionId, useUserAssembly, userFunctionCode);

                // Compile the UserHandler source code and then copy the assembly to a MemoryStream object
                memUserHandler = CreateMemoryStreamForUserHandlerCode(functionId, funcName, userHandlerCode, memUserFunction);
            }
            catch (Exception e)
            {
                Elog.Warning($"Error encountered: {e.GetType().Name}: {e.Message}");
                return 1;
            }

            // Load the assemblies into AssemblyLoadContext
            AssemblyLoadContext userAlc = new ($"UserFunction_{functionId}", true);

            // Share the host's dependencies, including Npgsql's CLR types and
            // the native resolvers. Only generated assemblies are collectible.
            userAlc.Resolving += (_, name) =>
                AssemblyLoadContext.GetLoadContext(typeof(Engine).Assembly).LoadFromAssemblyName(name);
            memUserFunction.Position = 0;
            memUserHandler.Position = 0;
            _ = userAlc.LoadFromStream(memUserFunction);
            Assembly userHandlerAssembly = userAlc.LoadFromStream(memUserHandler);

            if (is_trigger)
            {
                // Create the CachedTFunction to keep the function information
                CachedTrigger newCachedTFunction = new ()
                {
                    UserFunctionSourceCode = userFunctionCode,
                    UserHandlerSourceCode = userHandlerCode,
                    FunctionName = funcName,
                    UserAssemblyLoadContext = userAlc,
                    UserProcedure = GetDirectTDelegate(userHandlerAssembly),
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
                    SupportNullInput = supportNullInput,
                    UserAssemblyLoadContext = userAlc,
                    UserProcedure = GetDirectDelegate(userHandlerAssembly),
                };

                // Add the CachedFunction in the dictionary where the key is the function Id
                Engine.FuncBuiltCodeDict.Add(functionId, newCachedFunction);
            }

            memUserFunction.Close();
            memUserHandler.Close();

            return 0;
        }
    }
}
