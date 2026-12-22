// <copyright file="RecordHandler.cs" company="Brick Abode">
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
using System.Runtime.InteropServices;
using Npgsql;
using PlDotNET.Common;

namespace PlDotNET.Handler
{
    /// <summary>
    /// A type handler for the PostgreSQL record data type.
    /// </summary>
    /// <remarks>
    /// Normally when we need to convert dotnet values to PostgreSQL
    /// datum, we know the types at compile time and are able to
    /// generate precise code for the conversion.  However, Records
    /// can be dynamic, so we don't always know the types at compile
    /// time, so here we dynamically examine the objects and convert
    /// them to Datum, finally converting the entire set into a single
    /// Record datum.
    /// </remarks>
    [OIDHandler(OID.RECORDOID, OID.RECORDARRAYOID)]
    public class RecordHandler : ObjectTypeHandler<object?[]>
    {
        public RecordHandler()
        {
            this.ElementOID = OID.RECORDOID;
            this.ArrayOID = OID.RECORDARRAYOID;
        }

        [DllImport("pldotnet")]
        public static extern unsafe void pldotnet_ResizeResult(IntPtr output, nuint length);

        [DllImport("pldotnet")]
        public static extern int pldotnet_GetResultLength(IntPtr result);

        [DllImport("pldotnet")]
        public static extern int pldotnet_GetResult(
                              IntPtr result,
                              int offset,
                              out IntPtr value,
                              [MarshalAs(UnmanagedType.U1)] out bool is_null,
                              out OID oid);

        [DllImport("pldotnet")]
        public static extern int pldotnet_GetRecordAttributes(
                                IntPtr recordDatum,
                                int numAttrs,
                                IntPtr[] datums,
                                byte[] isNull,
                                OID[] oid);

        [DllImport("pldotnet")]
        public static extern int pldotnet_GetNumberOfRecordAttributes(IntPtr result);


        /// <summary>
        /// Converts a single value to its corresponding PostgreSQL data type and returns the datum and OID.
        /// It is for not nullable values. You must filter for nulls before calling.
        /// </summary>
        /// <param name="value">The value to be converted.</param>
        /// <returns>A tuple containing the datum and OID.</returns>
        public static (IntPtr, OID) SingleValueOutput(object value)
        {
            // Avoid constructing a disconnected parameter for common values
            // with a fixed default mapping. Explicit parameter types win.
            OID type = value switch
            {
                int => OID.INT4OID,
                long => OID.INT8OID,
                short => OID.INT2OID,
                bool => OID.BOOLOID,
                string => OID.TEXTOID,
                float => OID.FLOAT4OID,
                double => OID.FLOAT8OID,
                Guid => OID.UUIDOID,
                _ => default,
            };
            if (type != default) return (DatumConversion.OutputNullableValue(type, value), type);

            var parameter = value as NpgsqlParameter ?? new NpgsqlParameter { Value = value };
            OID oid = DatumConversion.ParameterOid(parameter);
            IntPtr datum = DatumConversion.OutputNullableValue(oid, parameter.Value);

            return (datum, oid);
        }

        /// <summary>Write one record into the caller's row-major SRF batch.</summary>
        public static void OutputBatchRow(object?[]? fields, Span<nint> values, Span<bool> nulls,
            ReadOnlySpan<OID> types)
        {
            if (fields == null)
            {
                nulls.Fill(true);
                values.Clear();
                return;
            }
            if (fields.Length != types.Length)
                throw new InvalidOperationException($"Expected {types.Length} record fields, received {fields.Length}.");

            for (int i = 0; i < fields.Length; ++i)
            {
                object? field = fields[i];
                nulls[i] = field is null or DBNull or NpgsqlParameter { Value: null or DBNull };
                if (nulls[i])
                {
                    values[i] = 0;
                    continue;
                }

                var (datum, type) = SingleValueOutput(field!);
                if (type != types[i])
                    throw new InvalidOperationException($"Record column {i + 1} expects {types[i]}, received {type}.");
                values[i] = datum;
            }
        }

        /// <inheritdoc />
        public override object?[] InputValue(IntPtr recordDatum)
        {
            // Return an empty array if the pointer is Null
            if (recordDatum == IntPtr.Zero)
            {
                return [];
            }

            int len = pldotnet_GetNumberOfRecordAttributes(recordDatum);

            IntPtr[] datums = new IntPtr[len];
            byte[] nullmap = new byte[len];
            OID[] oids = new OID[len];

            if (pldotnet_GetRecordAttributes(recordDatum, len, datums, nullmap, oids) != 0)
            {
                throw new SystemException($"Could not get records attributes from record datum at {recordDatum.ToInt64():x}");
            }

            object?[] objects = new object[len];

            for (int i = 0; i < len; i++)
            {
                objects[i] = nullmap[i] != 0 ? null : DatumConversion.InputValue(datums[i], oids[i], true);
            }

            return objects;
        }

        /// <inheritdoc />
        public override IntPtr OutputValue(object?[] values)
        {
            // for each
            throw new SystemException($"Do not call `OutputValue()` on a Record.");
        }

        /// <summary>
        /// Convert a C `pldotnet_Result*` into a C# `object[]`
        /// </summary>
        public object?[] InputGetValue(IntPtr result)
        {
            // Return an empty array if the pointer is Null
            if (result == IntPtr.Zero)
            {
                return [];
            }

            int len = pldotnet_GetResultLength(result);
            object?[] objects = new object[len];

            for (int i = 0; i < len; i++)
            {
                IntPtr datum;
                bool is_null;
                OID oid;

                if (pldotnet_GetResult(result, i, out datum, out is_null, out oid) != 0)
                {
                    throw new SystemException($"Could not get value {i} from pldotnet_Result at {result.ToInt64():x}");
                }

                objects[i] = is_null ? null : DatumConversion.InputValue(datum, oid, true);
            }

            return objects;
        }

        /// <summary>
        /// Sets the field value in the pldotnet_Result pointer at the specified offset.
        /// </summary>
        /// <param name="value">The value to set.</param>
        /// <param name="output">The pldotnet_Result pointer.</param>
        /// <param name="offset">The offset at which to set the field value.</param>
        public bool OutputSetField(object value, IntPtr output, int offset)
        {
            // A trigger has a declared column type, even for SQL NULL and
            // ambiguous CLR types (e.g. text/varchar, timestamp/timestamptz).
            pldotnet_GetResult(output, offset, out _, out _, out OID oid);
            object? field = value is NpgsqlParameter parameter ? parameter.Value : value;
            bool isNull = field is null or DBNull;
            IntPtr datum = isNull ? IntPtr.Zero : DatumConversion.OutputNullableValue(oid, field);
            OutputResult.SetDatumResult(datum, isNull, output, offset, (uint)oid);
            return true;
        }

        /// <summary>
        /// Convert a C# `object[]` into a C `pldotnet_Result*`
        /// </summary>
        public bool OutputSetValue(object[] values, IntPtr output)
        {
            if (values == null)
            {
                // FIXME, consider handling this better
                Elog.Info($"FIXME: returning 'true' on null input to OutputSetValue()");
                return true;
            }

            pldotnet_ResizeResult(output, (nuint)values.Length);

            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] == null)
                {
                    // We don't know the OID of NULL, but pldotnet_main.c
                    // should handle this gracefully for NULL.
                    OutputResult.SetDatumResult((IntPtr)0, true, output, i, 0);
                }
                else
                {
                    bool isNull = values[i] is NpgsqlParameter { Value: null or DBNull };
                    var (datum, oid) = SingleValueOutput(values[i]);
                    OutputResult.SetDatumResult(datum, isNull, output, i, (uint)oid);
                }
            }

            return true;
        }
    }
}
