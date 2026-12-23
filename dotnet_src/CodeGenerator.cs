// <copyright file="CodeGenerator.cs" company="Brick Abode">
//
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
// </copyright>

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using PlDotNET.Common;
using PlDotNET.Handler;

namespace PlDotNET
{
    internal sealed class CSharpCodeGenerator
    {
        public string FuncName;
        public uint ReturnTypeId;
        public bool Retset;
        public bool IsTrigger;
        public string[] ParamNames;
        public uint[] ParamTypes;
        public byte[] ParamModes;
        public int NumOutputValues;
        public string FuncBody;
        public bool SupportNullInput;
        public string ComplexReturnType;
        public string SimpleReturnType;
        public string[] DotnetTypes;
        public int BcsrOutputValues;
        private readonly bool utf8;
        private readonly bool query;

        public string UserFunctionPrefix = "PlDotNET.UserSpace.UserFunction";

        private static Lazy<string> Template(string name) =>
            new(() => File.ReadAllText(Path.Combine(Engine.AssemblyDirectory, "Templates", name)));
        private static readonly Lazy<string> HandlerTemplate = Template("UserHandler.tcs");
        private static readonly Lazy<string> TriggerTemplate = Template("UserTHandler.tcs");
        private static readonly Lazy<string> FunctionTemplate = Template("UserFunction.tcs");

        // A verbatim C# identifier has the same name and can also be a
        // keyword. Avoid loading the compiler's lexer on a disk cache hit.
        private static string Identifier(string name) => name.StartsWith('@') ? name : "@" + name;

        private static bool IsOutput(byte mode) => (ProArgMode)mode is ProArgMode.Out or ProArgMode.InOut;
        private static bool IsResultColumn(byte mode) => IsOutput(mode) || mode == (byte)ProArgMode.Table;

        // taken from catalog/pg_proc.h
        public enum ProArgMode : byte
        {
            [Description("PROARGMODE_IN")]
            In = (byte)'i',
            [Description("PROARGMODE_OUT")]
            Out = (byte)'o',
            [Description("PROARGMODE_INOUT")]
            InOut = (byte)'b',
            [Description("PROARGMODE_VARIADIC")]
            Variadic = (byte)'v',
            [Description("PROARGMODE_TABLE")]
            Table = (byte)'t',
        }

        public CSharpCodeGenerator(
            string funcName,
            uint returnTypeId,
            bool retset,
            bool is_trigger,
            string[] paramNames,
            uint[] paramTypes,
            byte[] paramModes,
            int num_output_values,
            string funcBody,
            bool supportNullInput)
        {
            // first set the simple values
            this.FuncName = funcName;
            this.ReturnTypeId = returnTypeId;
            this.Retset = retset;
            this.IsTrigger = is_trigger;
            this.ParamNames = paramNames;
            this.ParamTypes = paramTypes;
            this.ParamModes = paramModes;
            this.NumOutputValues = num_output_values;
            this.FuncBody = funcBody;
            this.SupportNullInput = supportNullInput;
            this.ComplexReturnType = this.GetReturnType(returnTypeId, false);
            this.SimpleReturnType = this.GetReturnType(returnTypeId, false);

            // A span can only borrow PostgreSQL storage during this call.
            // Keep nullable parameters, iterators and OUT modes on their normal path.
            var body = funcBody.AsSpan().TrimStart();
            int end = body.IndexOfAny('\r', '\n');
            this.utf8 = end >= 0 && body[..end].TrimEnd().SequenceEqual("// plcsharp-utf8");
            this.query = end >= 0 && body[..end].TrimEnd().SequenceEqual("// plcsharp-query");
            if (this.query)
            {
                if (retset || is_trigger || paramModes.Any(IsResultColumn)
                    || (OID)returnTypeId is OID.VOIDOID or OID.RECORDOID)
                    throw new NotSupportedException("// plcsharp-query requires a scalar function without OUT arguments.");
                this.SimpleReturnType = "string";
            }

            if (this.utf8)
            {
                if (supportNullInput || retset || is_trigger || paramModes.Any(IsResultColumn)
                    || (OID)returnTypeId is OID.VOIDOID or OID.RECORDOID
                    || !paramTypes.Contains((uint)OID.TEXTOID))
                    throw new NotSupportedException("// plcsharp-utf8 requires a STRICT scalar function with a text input and no OUT arguments.");
                if ((OID)returnTypeId == OID.TEXTOID)
                    this.SimpleReturnType = "ReadOnlySpan<byte>";
            }

            if (this.IsTrigger)
            {
                Debug.Assert(!this.Retset, "Cannot return `SETOF` from a trigger");
                Debug.Assert(this.ReturnTypeId == (uint)OID.TRIGGEROID, "Trigger functions must return TRIGGEROID");
                Debug.Assert(this.ParamNames.Length == 0, "Trigger functions can take no arguments");
                this.DotnetTypes = Array.Empty<string>();
                this.SimpleReturnType = "int";
                this.ComplexReturnType = "int";

                // triggers otherwise ignore paramNames, returnTypeId, etc, so we don't set them here
                return;
            }

            this.DotnetTypes = this.GetDotNetTypes();

            ////////////////////////////////////////
            // Handle table mode
            this.BcsrOutputValues = this.ParamModes.Contains((byte)ProArgMode.Table)
                    ? this.ParamModes.Count(mode => mode == (byte)ProArgMode.Table)
                    : this.NumOutputValues;

            // Generate the `IEnumerable<a, b, c>` for table mode
            this.ComplexReturnType = this.GetComplexReturnType(this.Retset);

            // How does retset work with records?
            //     - Table mode is retset, but we need the simple type without the `IEnumerable<>` around it
            //     - record with retset returns `IEnumerable<Object? []?>`
            //     - out variables return a record, but they are just `void` (in C#)
            this.SimpleReturnType = this.ParamModes.Contains((byte)ProArgMode.Table)
                    ? this.GetComplexReturnType(false)
                    : this.SimpleReturnType;
            if (this.ParamModes.Any(IsOutput))
            {
                this.SimpleReturnType = "void";
                this.ComplexReturnType = "void";
            }
        }

        /// <summary>
        /// Filter the necessary handlers that need to be created in the generated code.
        /// </summary>
        /// <returns>
        /// Returns the type handlers that need to be added in the dynamic code.
        /// </returns>
        public List<string> FilterHandlers()
        {
            // We need an NPGSQL object for all arguments: IN/OUT/INOUT.  Thus, we
            // do not filter here by paramMode.
            List<string> allHandlers = [];

            if ((OID)this.ReturnTypeId != OID.VOIDOID)
            {
                allHandlers.Add(DatumConversion.GetTypeHandlerName(this.ReturnTypeId));
            }

            for (int i = 0; i < this.ParamTypes.Length; i++)
            {
                allHandlers.Add(DatumConversion.GetTypeHandlerName(this.ParamTypes[i]));
            }

            return allHandlers.Distinct().ToList();
        }

        /// <summary>
        /// Prints the source code if Engine.PrintSourceCode is true.
        /// </summary>
        public void PrintSourceCode(string sourceCode)
        {
            if (Engine.PrintSourceCode)
            {
                Elog.Info("===========================");
                Elog.Info($"Source code:\n{sourceCode}");
                Elog.Info("===========================");
            }
        }

        /// <summary>
        /// A Nullable message to insert it into the dynamic code.
        /// </summary>
        /// <returns>
        /// Returns the Nullable message.
        /// </returns>
        public string GetNullableMessage()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"// As the SQL function named {this.FuncName} is `STRICT` or `RETURNS NULL ON NULL INPUT`,");
            sb.AppendLine("// `PL.NET` doesn't check whether any argument datum is null.");
            sb.AppendLine("// You can also set true for the `Engine.AlwaysNullable` variable");
            sb.AppendLine("// to always check whether the datum is null.");
            return sb.ToString();
        }

        public string BuildUserTHandlerSourceCode()
        {
            string sourceCode = TriggerTemplate.Value;

            string assemblyPath = string.Empty;
            _ = Engine.GetInformationFromUserAssembly(this.FuncBody, ref assemblyPath, ref this.UserFunctionPrefix, ref this.FuncName);

            sourceCode = sourceCode.Replace("// $handler_objects$", this.BuildHandlerObjects());

            sourceCode = sourceCode.Replace("// $user_function_call$", this.BuildFunctionCall());


            this.PrintSourceCode(sourceCode);

            return sourceCode;
        }

        /// <summary>
        /// Creates the source code for the UserHandler according to the programming language.
        /// </summary>
        /// <returns>
        /// Returns the generated UserHandler source code.
        /// </returns>
        public string BuildUserHandlerSourceCode()
        {
            if (this.IsTrigger)
            {
                return this.BuildUserTHandlerSourceCode();
            }

            string assemblyPath = string.Empty;
            _ = Engine.GetInformationFromUserAssembly(this.FuncBody, ref assemblyPath, ref this.UserFunctionPrefix, ref this.FuncName);

            string sourceCode = HandlerTemplate.Value;
            sourceCode = sourceCode.Replace("// $srf_cache$", this.BuildSRFCache());
            sourceCode = sourceCode.Replace("// $handler_objects$", this.BuildHandlerObjects());
            sourceCode = sourceCode.Replace("// $srf_begin$", this.BuildSRFBegin());
            sourceCode = sourceCode.Replace("// $create_arguments$", this.BuildCreateArguments());
            sourceCode = sourceCode.Replace("// $user_function_call$", this.BuildFunctionCall());
            sourceCode = sourceCode.Replace("// $srf_middle$", this.BuildSRFMiddle());
            sourceCode = sourceCode.Replace("// $call_set_result$", this.BuildCallSetResult());
            sourceCode = sourceCode.Replace("// $srf_end$", this.BuildSRFEnd());

            this.PrintSourceCode(sourceCode);

            return sourceCode;
        }

        /// <summary>
        /// Creates the SRF cache, or else a small comment if not SRF
        /// </summary>
        /// <remarks>
        /// We need the cache so that the IEnumerator is not garbage
        /// collected.  We store it here and then free it (delete from
        /// the cache) when we get CALL_SRF_CLEANUP.
        /// </remarks>
        /// <returns>
        /// Returns the generated source code.
        /// </returns>
        public string BuildSRFCache()
        {
            return this.Retset ?
                $@"// Layout matches SrfBatch in pldotnet_main.c
                private unsafe struct SrfBatch
                {{
                    public nint* Values;
                    public bool* Nulls;
                    public int Capacity;
                    public int Used;
                    public int Width;
                    public OID* Types;
                }}
                public static Dictionary<ulong, IEnumerator<{this.SimpleReturnType}>> EnumeratorCache = new Dictionary<ulong, IEnumerator<{this.SimpleReturnType}>>();" :
                    "// skipping SRF cache; not a set-returning function";
        }

        private string BuildSrfBatch()
        {
            if (!this.Retset || (OID)this.ReturnTypeId == OID.VOIDOID)
                return string.Empty;

            uint[] columns;
            if (this.ParamModes.Contains((byte)ProArgMode.Table))
                columns = this.ParamTypes.Where((_, i) => IsResultColumn(this.ParamModes[i])).ToArray();
            else if (this.NumOutputValues == 0)
                columns = (OID)this.ReturnTypeId == OID.RECORDOID ? [] : [this.ReturnTypeId];
            else
                return string.Empty;

            var writes = new StringBuilder();
            if (columns.Length == 0)
            {
                writes.AppendLine("int start = i * batch->Width;");
                writes.AppendLine("RecordHandler.OutputBatchRow(item, values.Slice(start, batch->Width), " +
                    "nulls.Slice(start, batch->Width), new ReadOnlySpan<OID>(batch->Types, batch->Width));");
            }

            for (int col = 0; col < columns.Length; ++col)
            {
                uint type = columns[col];
                string method = DatumConversion.ArrayTypes.ContainsKey((OID)type)
                    ? "OutputNullableArray" : "OutputNullableValue";
                string handler = DatumConversion.GetTypeHandlerName(type);
                string field = columns.Length == 1 ? "item" : $"item.Item{col + 1}";
                string slot = columns.Length == 1 ? "i" : $"i * {columns.Length} + {col}";
                writes.AppendLine($"nulls[{slot}] = {field} == null;");
                writes.AppendLine($"values[{slot}] = {handler}Obj.{method}({field});");
            }

            return $$"""
                if (call_mode == (int)CallMode.SrfBatch)
                {
                    var batch = (SrfBatch*)output;
                    const int declaredWidth = {{columns.Length}};
                    if (declaredWidth != 0 && batch->Width != declaredWidth)
                        throw new InvalidOperationException("Unexpected SRF row width.");
                    int cells = batch->Capacity * batch->Width;
                    var values = new Span<nint>(batch->Values, cells);
                    var nulls = new Span<bool>(batch->Nulls, cells);
                    var iterator = EnumeratorCache[call_id];
                    for (int i = 0; i < batch->Capacity; ++i)
                    {
                        if (!iterator.MoveNext())
                        {
                            batch->Used = i;
                            return (int)ReturnMode.SrfDone;
                        }
                        var item = iterator.Current;
                        {{writes}}
                    }
                    batch->Used = batch->Capacity;
                    return (int)ReturnMode.SrfNext;
                }
                """;
        }

        /// <summary>
        /// Creates the opening for SRF handling, or else a small comment if not SRF
        /// </summary>
        /// <remarks>
        /// Generated SRF-handling code:
        ///     1. If CALL_SRF_FIRST, then
        /// that is the end, because the outer code cascades into input
        /// value setup and calling the function.
        /// </remarks>
        /// <returns>
        /// Returns the generated source code.
        /// </returns>
        public string BuildSRFBegin()
        {
            if (!this.Retset)
            {
                return "// skipping SRF setup; not a set-returning function";
            }

            return BuildSrfBatch() + @"
                    // Elog.Info($""Entering inside SRF code. call_id: {call_id}"");
                    if (call_mode == (int)CallMode.SrfFirst){
                        // Elog.Info($""Got SRF_FIRST on call_id {call_id}"");
                        ";
        }

        /// <summary>
        /// Creates the middle of the SRF handling, or else a small comment if not SRF
        /// </summary>
        /// <remarks>
        /// 1. we end the SRF_FIRST handling
        /// 2. we open the SRF_NEXT handling
        /// </remarks>
        /// <returns>
        /// Returns the generated source code.
        /// </returns>
        public string BuildSRFMiddle()
        {
            if (!this.Retset)
            {
                return "// skipping SRF middle; not a set-returning function";
            }

            var ret = @"
                    // Elog.Info($""Got SRF result ({result.GetType().Name}) {result}"");
                    var enumerator = result.GetEnumerator();
                    // Elog.Info($""Got SRF enumerator ({enumerator.GetType().Name}) {enumerator}; adding to cache under [{call_id}]"");
                    EnumeratorCache.Add(call_id, enumerator);
                    // Elog.Info($""Returning SRF_NEXT"");
                    return (int)ReturnMode.SrfNext;
                } else if (call_mode == (int)CallMode.SrfNext){
                    // Elog.Info($""Getting SRF enumerator (call_id {call_id})"");
                    // List<ulong> keyList = new List<ulong>(EnumeratorCache.Keys);
                    // Elog.Info($""EnumeratorCache.Keys: {string.Join(""\t"", keyList)}, call_id: {call_id}"");

                    var enumerator = EnumeratorCache[call_id];
                    // Elog.Info($""Got SRF enumerator ({enumerator.GetType().Name}) {enumerator}"");
                    if (enumerator.MoveNext() == false) {
                        // Elog.Info($""Enumerator is done; returning SRF_DONE"");
                        return (int)ReturnMode.SrfDone;
                    }
                    // Elog.Info($""Getting SRF current value"");
                    ";

            if (this.ParamModes.Contains((byte)ProArgMode.Table))
            {
                List<string> table_args = [];
                int argc = this.ParamTypes.Length;

                // assign them
                for (int i = 0; i < argc; i++)
                {
                    if (this.ParamModes[i] == (char)ProArgMode.Table)
                    {
                        table_args.Add($"argument_{i}");
                    }
                }

                string target = table_args.Count == 1 ? table_args[0] : $"({string.Join(", ", table_args)})";
                ret += $"\nvar {target} = enumerator.Current;\n";
            }
            else
            {
                ret += "var result = enumerator.Current;\n";
            }

            ret += @"
                    // Elog.Info($""Got next result {result}"");
                    // we now cascade to returning the value";
            return ret;
        }

        /// <summary>
        /// Creates the end of the SRF handling, or else a small comment if not SRF
        /// </summary>
        /// <remarks>
        /// 1. we return mode SrfNext
        /// 2. we close the SRF_NEXT handling
        /// 3. we handle CALL_SRF_CLEANUP
        /// 4. we error on all other cases
        /// </remarks>
        /// <returns>
        /// Returns the generated source code.
        /// </returns>
        public string BuildSRFEnd()
        {
            if (!this.Retset)
            {
                return this.query ? "return (int)ReturnMode.Query;" : "return (int)ReturnMode.Normal;";
            }

            return @"
                            return (int)ReturnMode.SrfNext;
                        } else if (call_mode == (int)CallMode.SrfCleanup){
                            if (EnumeratorCache.Remove(call_id, out var finished)) finished.Dispose();
                            return (int)ReturnMode.SrfDone;
                        }
                        Elog.Warning($""Unrecognized call mode: {call_mode}"");
                        return (int)ReturnMode.Error;
                        ";
        }

        /// <summary>
        /// Creates the source code for the UserFunction.
        /// </summary>
        /// <remarks>
        /// If the user provides an assembly file, this function returns the SQL user function body,
        /// i.e., 'UserAssembly.dll:UserNamespace.UserClass!FunctionName'.
        /// </remarks>
        /// <returns>
        /// Returns the generated UserFunction source code.
        /// </returns>
        public string BuildUserFunctionSourceCode()
        {
            if (Engine.ValidateUserAssembly(this.FuncBody))
            {
                return this.FuncBody;
            }

            string sourceCode = FunctionTemplate.Value;
            sourceCode = sourceCode.Replace("// $user_function_declaration$", this.BuildUserFunction());


            this.PrintSourceCode(sourceCode);

            return sourceCode;
        }

        public string GetReturnType(uint returnTypeId, bool retset)
        {
            if ((OID)returnTypeId == OID.TRIGGEROID)
            {
                return "int";
            }

            string returnType = DatumConversion.ArrayTypes.ContainsKey((OID)returnTypeId) ? "Array" : DatumConversion.SupportedTypesStr[(OID)returnTypeId];
            string nullAbleOutput = SetTypeAsNullable(returnType);
            returnType = retset ? SetTypeAsSequence(returnType, retset) : nullAbleOutput;
            return returnType;
        }

        private string BuildHandlerObjects()
        {
            var sb = new System.Text.StringBuilder();
            foreach (string handler in this.FilterHandlers())
            {
                sb.AppendLine($"public static {handler} {handler}Obj = new {handler}();");
            }

            return sb.ToString();
        }

        private string BuildCreateArguments()
        {
            var sb = new System.Text.StringBuilder();
            int argc = this.ParamTypes.Length;
            int skips = 0;

            sb.AppendLine(this.SupportNullInput ? string.Empty : this.GetNullableMessage());
            sb.AppendLine($"// BEGIN create arguments for {this.FuncName}");

            for (int i = 0; i < argc; i++)
            {
                string argType = (IsOutput(this.ParamModes[i]) || this.SupportNullInput) ? $"{this.DotnetTypes[i]}?" : this.DotnetTypes[i];
                byte paramMode = this.ParamModes[i];
                if ((ProArgMode)paramMode is ProArgMode.In or ProArgMode.InOut)
                {
                    if (this.utf8 && (OID)this.ParamTypes[i] == OID.TEXTOID)
                    {
                        sb.AppendLine($"var argument_{i} = TextHandler.InputUtf8(arguments[{i}]);");
                        continue;
                    }

                    string handler = DatumConversion.GetTypeHandlerName(this.ParamTypes[i]);
                    string null_input = this.SupportNullInput ? $", isnull[{i - skips}]" : string.Empty;

                    string inputMethod = DatumConversion.ArrayTypes.ContainsKey((OID)this.ParamTypes[i]) ?
                        (this.SupportNullInput ? "InputNullableArray" : "InputArray") :
                        (this.SupportNullInput ? "InputNullableValue" : "InputValue");
                    sb.AppendLine($"{argType} argument_{i} = {handler}Obj.{inputMethod}(arguments[{i - skips}]{null_input});");
                }
                else if (paramMode == (byte)ProArgMode.Out)
                {
                    sb.AppendLine($"// Argument argument_{i} is {argType} because it's an output ('{((char)paramMode).ToString()}') variable");
                    sb.AppendLine($"{argType} argument_{i};");
                    skips += 1;
                }
                else if (paramMode == (byte)ProArgMode.Table)
                {
                    sb.AppendLine($"// Argument argument_{i} is a table argument; skipped");
                }
                else
                {
                    throw new SystemException($"Unsupported mode {paramMode} on parameter number {i} of {this.FuncName}: all modes are {string.Join(", ", this.ParamModes)}.  [1]");
                }
            }

            sb.Append($"// END create arguments for {this.FuncName}");
            return sb.ToString();
        }

        private string BuildFunctionCall()
        {
            var sb = new System.Text.StringBuilder();
            string aux = this.SupportNullInput ? "?" : string.Empty;
            List<string> parameters = [];

            sb.AppendLine(string.Empty);

            if (this.IsTrigger)
            {
                // Triggers are simple:
                //     - they take no arguments, other than the TriggerData
                //     - they return an integer, same as UserHandler
                string trigger_string = $@"
                    try
                    {{
                        rv = (int){this.UserFunctionPrefix}.{Identifier(this.FuncName)}(tg);

                    }}
                    catch (Exception ex) when (ex.GetBaseException() is not (Npgsql.PostgresException or OperationCanceledException))
                    {{
                        Elog.Warning(""Trigger gave an error: "" + ex.ToString());
                        return (int)ReturnMode.Error;
                    }}

                ";
                sb.Append(trigger_string);
                return sb.ToString();
            }

            if (this.SimpleReturnType != "void")
            {
                sb.AppendLine("var result = ");
            }

            sb.Append($"{this.UserFunctionPrefix}.{Identifier(this.FuncName)}(");
            for (int i = 0, argc = this.DotnetTypes.Length; i < argc; i++)
            {
                byte mode = this.ParamModes[i];

                if (mode == (byte)ProArgMode.In)
                {
                    parameters.Add($"({this.DotnetTypes[i]}{aux}) argument_{i}");
                }
                else if (mode == (byte)ProArgMode.InOut || mode == (byte)ProArgMode.Out)
                {
                    string prefix = mode == (byte)ProArgMode.InOut ? "ref" : "out";
                    parameters.Add($"{prefix} argument_{i}");
                }
                else if (mode == (byte)ProArgMode.Table)
                {
                    // Table arguments are not actually arguments
                    // No action here
                }
                else
                {
                    throw new SystemException($"Unrecognized parameter mode: {mode}, slot {i}");
                }
            }

            sb.Append(string.Join(", ", parameters));

            sb.Append(");");
            return sb.ToString();
        }

        private string BuildCallSetResult()
        {
            if (this.query) return "OutputResult.SetQuery(output, result);";
            var sb = new System.Text.StringBuilder();
            bool is_out = this.ParamModes.Any(mode => (mode == (byte)ProArgMode.Out)
                    || (mode == (byte)ProArgMode.InOut)
                    || (mode == (byte)ProArgMode.Table));

            if ((OID)this.ReturnTypeId == OID.VOIDOID)
            {
                return string.Empty;
            }

            if ((OID)this.ReturnTypeId == OID.RECORDOID)
            {
                if (!is_out)
                {
                    sb.AppendLine("// Records are handled and set in one step");
                    sb.AppendLine("RecordHandlerObj.OutputSetValue(result, output);");
                    return sb.ToString();
                }
            }

            // This just assigns the Datum in the case where we want the return value.
            // That is, not using INOUT or OUT arguments.
            sb.AppendLine(string.Empty);
            sb.AppendLine($"// Handling {this.NumOutputValues} output values");
            if (this.NumOutputValues == 0)
            {
                if (this.utf8 && (OID)this.ReturnTypeId == OID.TEXTOID)
                {
                    // Span equality checks the address and length. Slices and
                    // newly produced bytes still require validation and a copy.
                    sb.Append("IntPtr resultDatum = ");
                    for (int i = 0; i < this.ParamTypes.Length; ++i)
                        if ((OID)this.ParamTypes[i] == OID.TEXTOID)
                            sb.Append($"result == argument_{i} ? arguments[{i}] : ");
                    sb.AppendLine("TextHandler.OutputUtf8(result);");
                    sb.AppendLine($"OutputResult.SetDatumResult(resultDatum, false, output, 0, {this.ReturnTypeId});");
                    return sb.ToString();
                }

                sb.AppendLine($"// Handling normal function return (no INOUT/OUT arguments)");
                string output_handler = DatumConversion.ArrayTypes.ContainsKey((OID)this.ReturnTypeId) ? "OutputNullableArray" : "OutputNullableValue";
                // An unchanged immutable string may reuse the original varlena,
                // including toasted values. Only borrow from this scalar call.
                sb.Append("IntPtr resultDatum = ");
                if (!this.Retset && (OID)this.ReturnTypeId is OID.TEXTOID or OID.VARCHAROID or OID.BPCHAROID)
                {
                    for (int i = 0; i < this.ParamTypes.Length; ++i)
                    {
                        if (this.ParamTypes[i] == this.ReturnTypeId)
                            sb.Append($"result != null && object.ReferenceEquals(result, argument_{i}) ? arguments[{i}] : ");
                    }
                }
                sb.AppendLine($"{DatumConversion.GetTypeHandlerName(this.ReturnTypeId)}Obj.{output_handler}(result);");
                sb.AppendLine($"OutputResult.SetDatumResult(resultDatum, result == null, output, 0, {this.ReturnTypeId});");
            }
            else if (this.NumOutputValues == 1)
            {
                // find the 1 output value and return it
                int output_parameter_offset = Array.FindIndex(this.ParamModes, IsResultColumn);
                var outResultName = $"argument_{output_parameter_offset}";
                string outHandler = DatumConversion.ArrayTypes.ContainsKey((OID)this.ReturnTypeId) ? "OutputNullableArray" : "OutputNullableValue";

                if (output_parameter_offset == -1)
                {
                    throw new SystemException($"Could not find output parameter from modes: {string.Join(", ", this.ParamModes)}");
                }

                sb.AppendLine($"// Handling single OUT return value `{outResultName}`, in slot {output_parameter_offset}");
                sb.AppendLine($"IntPtr resultDatum = {DatumConversion.GetTypeHandlerName(this.ReturnTypeId)}Obj.{outHandler}({outResultName});");
                sb.AppendLine($"OutputResult.SetDatumResult(resultDatum, {outResultName} == null, output, 0, {this.ReturnTypeId});");
            }
            else if (this.NumOutputValues > 1)
            {
                int i;
                int skips = 0;

                for (i = 0; i < this.ParamNames.Length; i++)
                {
                    if (!IsResultColumn(this.ParamModes[i]))
                    {
                        sb.AppendLine($"// Skipping non-output-mode ({((char)this.ParamModes[i]).ToString()}) argument {i}");
                        skips += 1;
                        continue;
                    }

                    string handler = DatumConversion.GetTypeHandlerName(this.ParamTypes[i]);
                    var outResultName = $"argument_{i}";
                    var outputHandler = DatumConversion.ArrayTypes.ContainsKey((OID)this.ParamTypes[i]) ? "OutputNullableArray" : "OutputNullableValue";
                    sb.AppendLine($"// Adding output-mode ({((char)this.ParamModes[i]).ToString()}) argument {i} for oid {this.ReturnTypeId}");
                    sb.AppendLine($"IntPtr resultDatum_{i} = {handler}Obj.{outputHandler}({outResultName});");
                    sb.AppendLine($"OutputResult.SetDatumResult(resultDatum_{i}, argument_{i} == null, output, {i - skips}, {(int)this.ParamTypes[i]});");
                }
            }
            else
            {
                throw new SystemException($"Unsupported number of arguments: {this.NumOutputValues}");
            }

            return sb.ToString();
        }

        private string BuildUserFunction()
        {
            var sb = new System.Text.StringBuilder();
            string aux = this.SupportNullInput ? "?" : string.Empty;
            List<string> parameters = [];

            // A dedicated marker allows inline entity and context declarations
            // alongside a normal function body without escaping the template.
            string[] parts = this.FuncBody.Split("\n// plcsharp-members", 2, StringSplitOptions.None);
            string members = parts.Length == 2 ? parts[1] : string.Empty;

            // for Set-Returning Functions, we create a C# generator
            if (this.IsTrigger)
            {
                sb.Append($"public static ReturnMode {Identifier(this.FuncName)}(TriggerData tg");
                sb.Append($") {{\n#line 1\n{parts[0]}\n}}\n{members}");
                return sb.ToString();
            }

            sb.Append($"public static {this.ComplexReturnType} {Identifier(this.FuncName)}(");

            for (int i = 0, argc = this.DotnetTypes.Length; i < argc; i++)
            {
                byte mode = this.ParamModes[i];

                if (mode == (byte)ProArgMode.In)
                {
                    parameters.Add($"{this.DotnetTypes[i]}{aux} {Identifier(this.ParamNames[i])}");
                }
                else if (mode == (byte)ProArgMode.InOut || mode == (byte)ProArgMode.Out)
                {
                    string prefix = mode == (byte)ProArgMode.InOut ? "ref" : "out";
                    parameters.Add($"{prefix} {this.DotnetTypes[i]}? {Identifier(this.ParamNames[i])}");
                }
                else if (mode == (byte)ProArgMode.Table)
                {
                    // Table arguments are actually records
                    // No action here
                }
                else
                {
                    throw new SystemException($"Unsupported mode {mode} on parameter number {i} of {this.FuncName}: all modes are {string.Join(", ", this.ParamModes)}.  [2]");
                }
            }

            sb.Append(string.Join(", ", parameters));

            sb.Append($") {{\n#line 1\n{parts[0]}\n}}\n{members}");
            return sb.ToString();
        }

        private string[] GetDotNetTypes()
        {
            return this.ParamTypes.Select(t => this.utf8 && (OID)t == OID.TEXTOID ? "ReadOnlySpan<byte>" :
                DatumConversion.ArrayTypes.ContainsKey((OID)t) ? "Array" : DatumConversion.SupportedTypesStr[(OID)t]).ToArray();
        }

        private string GetComplexReturnType(bool retset)
        {
            // ComplexReturnType is:
            //     - `IEnumerable<int, string>` if it's retset
            //     - `int`/`void`/etc otherwise
            // otherwise the plain type.
            string returnType;

            // A one-column TABLE yields the nullable scalar itself. C# has
            // no single-element tuple declaration or deconstruction syntax.
            if (this.NumOutputValues == 1 && this.ParamModes.Contains((byte)ProArgMode.Table))
            {
                int col = Array.IndexOf(this.ParamModes, (byte)ProArgMode.Table);
                returnType = this.GetReturnType(this.ParamTypes[col], false);
            }
            else if (!this.ParamModes.Any(IsResultColumn))
            {
                returnType = this.SimpleReturnType;
            }
            else
            {
                // Filter by paramModes to get INOUT, OUT, and TABLE arguments
                var filteredParams = this.ParamNames.Zip(this.ParamTypes, (name, typeId) => new { Name = name, TypeId = typeId })
                    .Zip(this.ParamModes, (pair, mode) => new { pair.Name, pair.TypeId, Mode = mode })
                    .Where(param => IsResultColumn(param.Mode));


                // does not handle `void` return types, as they're meaningless
                var args = filteredParams.Select(param =>
                        $"{(DatumConversion.ArrayTypes.ContainsKey((OID)param.TypeId) ? "Array" : DatumConversion.SupportedTypesStr[(OID)param.TypeId])}? {Identifier(param.Name)}")
                    .ToList();

                // join the args and put parentheses around compound types
                returnType = string.Join(", ", args);
                returnType = (args.Count > 1) ? $"({returnType})" : returnType;
            }

            // make it an IEnumerable if it's a retset
            returnType = retset ? $"IEnumerable<{returnType}>" : $"{returnType}";

            return returnType;
        }

        private string SetTypeAsNullable(string type)
        {
            return (type == "void") ? type : $"{type}?";
        }

        private string SetTypeAsSequence(string type, bool retset)
        {
            string nullableType = SetTypeAsNullable(type);
            return retset ? $"IEnumerable<{nullableType}>" : nullableType;
        }
    }
}
