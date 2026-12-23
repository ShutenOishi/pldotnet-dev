// <copyright file="GenericHandler.cs" company="Brick Abode">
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
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using PlDotNET.Common;

namespace PlDotNET.Handler
{
    /// <summary>
    /// A class to handle with null values in arrays.
    /// </summary>
    public static class NullMap
    {
        /// <summary>
        /// This function checks the PostgreSQL nullmap to identify if an
        /// element of the array is null.
        /// </summary>
        /// <remarks>
        /// According to the PostgreSQL convention an empty nullmap means that
        /// no elements are null.
        /// </remarks>
        /// <param name="nullmap">The PostgreSQL nullmap.</param>
        /// <param name="offset">The element offset.</param>
        /// <returns>
        /// Whether the nullmap contains any null values.
        /// </returns>
        public static bool CheckNullValue(ReadOnlySpan<byte> nullmap, int offset)
        {
            int byteLen = nullmap.Length;
            if (byteLen == 0)
            {
                return false;
            }

            if ((uint)offset / 8 >= byteLen)
            {
                throw new ArgumentOutOfRangeException("Illegal offset");
            }

            int byteOffset = offset / 8;
            int bitOffset = offset % 8;
            byte relevantByte = nullmap[byteOffset];
            int isNull = (relevantByte >> bitOffset) & 0x1;

            return isNull != 1;
        }
    }

    /// <summary>
    /// Base class for all classes which represent the data type handlers.
    /// </summary>
    /// <remarks>
    /// Do not use it directly. Instead see StructTypeHandler.&lt;T&gt; and ObjectTypeHandler.&lt;T&gt;.
    /// </remarks>
    public abstract class BaseTypeHandler<T>
    {
        // Variable-size native constructors return NULL on invalid dimensions.
        protected static IntPtr RequireDatum(IntPtr datum) => datum != 0 ? datum :
            throw new ArgumentOutOfRangeException(nameof(datum), "Invalid PostgreSQL datum size or shape.");

        public OID ElementOID = OID.ANYOID;

        public OID ArrayOID = OID.ANYARRAYOID;

        /// <summary>
        /// Converts a PostgreSQL datum to .NET value.
        /// </summary>
        /// <param name="datum">The PostgreSQL datum.</param>
        /// <returns> Returns the .NET value. </returns>
        public abstract T InputValue(IntPtr datum);

        /// <summary>
        /// Converts a .NET value to PostgreSQL datum.
        /// </summary>
        /// <param name="value">The .NET value.</param>
        /// <returns> Returns the PostgreSQL datum. </returns>
        public abstract IntPtr OutputValue(T value);

        /// <summary>
        /// Gets the type of the nullable version of the type.
        /// </summary>
        /// <returns> Returns the type of the nullable version of the type. </returns>
        public abstract Type GetNullableType();

        /// <summary>
        /// Converts the input array to a multi-dimensional array of type T.
        /// </summary>
        /// <param name="datum">The input array (the PostgreSQL datum pointer).</param>
        /// <param name="allowsNullElements">Indicates whether null elements are allowed in the array.</param>
        /// <returns>A multi-dimensional array of type T.</returns>
        public object InputArrayT(IntPtr datum, bool allowsNullElements = false) =>
            InputArray(datum, allowsNullElements);

        /// <summary>
        /// Converts a nullable array of a specific type from a native pointer to a managed object.
        /// </summary>
        /// <param name="datum">The PostgreSQL pointer to the array.</param>
        /// <param name="isnull">A flag indicating whether the array is null.</param>
        /// <param name="allowsNullElements">A flag indicating whether the array allows null elements.</param>
        /// <returns>The managed object representing the nullable array.</returns>
        public object? InputNullableArrayT(IntPtr datum, bool isnull, bool allowsNullElements = false)
        {
            return isnull ? null : this.InputArrayT(datum, allowsNullElements);
        }

        /// <summary>
        /// Checks if the PostreSQL array is null. If the datum is null, it returns
        /// null. Otherwise, it calls the InputArray method.
        /// </summary>
        /// <returns>
        /// An Array Object if the Datum is not null. Otherwise returns null.
        /// </returns>
        public Array? InputNullableArray(IntPtr datum, bool isnull)
        {
            return isnull ? null : this.InputArray(datum);
        }

        /// <summary>
        /// Checks if Array object is null. If so, it returns a Datum Int32, otherwise
        /// it calls the OutputArray method.
        /// </summary>
        /// <returns>
        /// An Array Datum if the value is not null. Otherwise returns an Integer Datum.
        /// </returns>
        public IntPtr OutputNullableArray(Array? value)
        {
            return (value == null) ? IntHandler.pldotnet_CreateDatumInt32(0) : this.OutputArray((Array)value);
        }

        /// <summary>
        /// Converts a PostgreSQL array (multidimensional or not) in an Array object (dotnet style).
        /// If the PostgreSQL array has null values, this function calls InputArrayWithNull
        /// to correctly handle with this array.
        /// </summary>
        /// <param name="datum">The PostgreSQL array.</param>
        /// <returns> An Array object (multidimensional or not).</returns>
        public unsafe Array InputArray(IntPtr datum, bool allowsNullElements = false)
        {
            int ndims = 0;
            int[] rawDims = new int[ArrayHandler.Maxdim];
            byte* nullmap = null;
            int typeId = 0;

            ArrayHandler.pldotnet_GetArrayAttributes(datum, ref typeId, ref ndims, rawDims, ref nullmap);

            if ((uint)ndims > rawDims.Length) throw new InvalidOperationException("Invalid array rank.");
            if (ndims == 0)
            {
                return allowsNullElements ? Array.CreateInstance(GetNullableType(), 0) : Array.Empty<T>();
            }

            int[] dims = rawDims[..ndims];
            int nelems = 1;
            for (int i = 0; i < ndims; i++)
            {
                nelems = checked(nelems * dims[i]);
            }

            IntPtr[] datums = new IntPtr[nelems];
            int arrayRet = ArrayHandler.pldotnet_GetArrayDatum(datum, datums, nelems, typeId);

            if (arrayRet != 0)
            {
                throw new System.Exception($"Got error from pldotnet_GetArrayDatum(): {arrayRet}");
            }

            if (nullmap != null || allowsNullElements)
            {
                ReadOnlySpan<byte> bits = nullmap == null ? [] : new(nullmap, checked(nelems + 7) / 8);
                return InputArrayWithNull(datums, dims, bits);
            }

            T[] ret = new T[datums.Length];
            for (int i = 0; i < datums.Length; i++)
            {
                ret[i] = this.InputValue(datums[i]);
            }

            // If the array is one-dimensional, return it as it does not need to be reshaped.
            if (ndims == 1)
            {
                return ret;
            }

            Array ret2 = Array.CreateInstance(typeof(T), dims);
            ArrayManipulation.ReshapeArray(ret, ref ret2);

            return ret2;
        }

        /// <summary>
        /// Creates a PostgreSQL array from an Array object and the OID of its element.
        /// </summary>
        /// <param name="value">The dotnet array.</param>
        /// <returns> Returns a PostgreSQL array.</returns>
        public IntPtr OutputArray(Array value)
        {
            if (value.Rank > ArrayHandler.Maxdim)
                throw new ArgumentException("Too many array dimensions for PostgreSQL.");
            int[] lengths = new int[value.Rank];
            for (int i = 0; i < lengths.Length; i++) lengths[i] = value.GetLength(i);

            // CLR array enumeration is row-major at every rank. Allocate the
            // SQL NULL vector only when the first missing element is seen.
            var datums = new IntPtr[value.Length];
            byte[]? nulls = null;
            int position = 0;
            foreach (object? item in value)
            {
                if (item is null)
                    (nulls ??= new byte[value.Length])[position] = 1;
                else
                    datums[position] = OutputValue((T)item);
                position++;
            }

            return RequireDatum(ArrayHandler.pldotnet_CreateDatumArray((int)ElementOID, value.Rank, lengths, datums, nulls));
        }

        /// <summary>
        /// Converts a PostgreSQL array with null values in an Array object (dotnet style).
        /// This function is called from InputArray.
        /// </summary>
        /// <param name="datums">The flat list of datums.</param>
        /// <param name="dims">The size of each dimension.</param>
        /// <param name="nullmap">The PostgreSQL nullmap.</param>
        /// <returns> Returns an Array object (multidimensional or not).</returns>
        private Array InputArrayWithNull(IntPtr[] datums, int[] dims, ReadOnlySpan<byte> nullmap)
        {
            int nelms = datums.Length;
            Array ret = Array.CreateInstance(this.GetNullableType(), nelms);

            for (int i = 0; i < nelms; i++)
            {
                bool isNull = NullMap.CheckNullValue(nullmap, i);
                ret.SetValue(isNull ? null : this.InputValue(datums[i]), i);
            }

            if (dims.Length == 1) return ret;
            Array ret2 = Array.CreateInstance(this.GetNullableType(), dims);
            ArrayManipulation.ReshapeArray(ret, ref ret2);
            return ret2;
        }

    }

    /// <summary>
    /// Base class for all classes which represent the data type handlers that use struct.
    /// </summary>
    /// <remarks>
    /// Use it for int, float, NpgsqlPoint, and other structs.
    /// </remarks>
    public abstract class StructTypeHandler<T> : BaseTypeHandler<T>
        where T : struct
    {
        /// <summary>
        /// Check if the PostgreSQL datum is null. If the datum is null, it returns null.
        /// Otherwise, call the abstract method InputValue.
        /// </summary>
        /// <returns>
        /// A .NET type if the Datum is not null. Otherwise returns null.
        /// </returns>
        public T? InputNullableValue(IntPtr datum, bool isnull)
        {
            return isnull ? null : this.InputValue(datum);
        }

        /// <inheritdoc/>
        public override Type GetNullableType()
        {
            return typeof(T?);
        }

        /// <summary>
        /// Check if the .NET value is null. If the value is null, it returns a Datum(0).
        /// Otherwise, call the abstract method OutputValue.
        /// </summary>
        /// <returns>
        /// The suitable Datum if the .NET value is not null. Oherwise returns an Integer Datum.
        /// </returns>
        public IntPtr OutputNullableValue(T? value)
        {
            return value == null ? IntHandler.pldotnet_CreateDatumInt32(0) : this.OutputValue((T)value);
        }

    }

    /// <summary>
    /// Base class for all classes which represent the data type handlers that use class.
    /// </summary>
    /// <remarks>
    /// Use it for string, PhysicalAddress, BitArray, and other classes.
    ///
    /// It might appear as if this code is identical between
    /// StructTypeHandler and ObjectTypeHandler, but the meaning of
    /// T? is subtly different, so we did it this way on purpose.
    /// If you can successfully unify them, then we'd love to
    /// see a merge request, but tread carefully.  Also, it's
    /// harmless, so not super important.
    /// </remarks>
    public abstract class ObjectTypeHandler<T> : BaseTypeHandler<T>
        where T : class
    {
        /// <summary>
        /// Check if the PostgreSQL datum is null. If the Datum is null, it returns null.
        /// Otherwise, call the abstract method InputValue.
        /// </summary>
        /// <returns>
        /// A .NET type if the Datum is not null. Otherwise returns null.
        /// </returns>
        public T? InputNullableValue(IntPtr datum, bool isnull)
        {
            return isnull ? null : this.InputValue(datum);
        }

        /// <inheritdoc/>
        public override Type GetNullableType()
        {
            return typeof(T);
        }

        /// <summary>
        /// Check if the .NET value is null. If the value is null, it returns a Datum(0).
        /// Otherwise, call the abstract method OutputValue.
        /// </summary>
        /// <returns>
        /// The suitable Datum if the .NET value is not null. Oherwise returns an Integer Datum.
        /// </returns>
        public IntPtr OutputNullableValue(T? value)
        {
            return value == null ? IntHandler.pldotnet_CreateDatumInt32(0) : this.OutputValue(value!);
        }

    }

    /// <summary>
    ///
    /// </summary>
    public class OIDHandler : System.Attribute
    {
        public OID BaseType;
        public OID ArrayType;

        public OIDHandler(OID baseType, OID arrayType)
        {
            this.BaseType = baseType;
            this.ArrayType = arrayType;
        }
    }

    /// <summary>
    /// Provides a set of methods for setting the result datum of a user function to an output object.
    /// </summary>
    public class OutputResult
    {
        /// <summary>Pass one positional statement back to the native scalar handler.</summary>
        public static void SetQuery(IntPtr output, string sql)
        {
            Spi.ThrowIfCancellationRequested();
            if (!SpiSql.CanExecuteDirectly(sql))
                throw new ArgumentException("Return one SQL statement with positional parameters ($1, $2, ...).");
            SetDatumResult(StringHandler.WriteUtf8(sql), false, output, 0, (uint)OID.TEXTOID);
        }

        /// <summary>
        /// C function declared in pldotnet_conversions.h.
        /// See ::pldotnet_SetResult().
        /// </summary>
        [DllImport("pldotnet")]
        public static extern unsafe int pldotnet_SetResult(IntPtr output, int offset, IntPtr value, bool isnull, uint oid);

        /// <summary>
        /// Sets the result datum of a user function to an output object.
        /// </summary>
        /// <param name="resultDatum">A pointer to the result datum to be set.</param>
        /// <param name="isNull">A value indicating whether the result datum is null. Set to `true` if
        /// the result datum is null, and `false` otherwise.</param>
        /// <param name="output">A pointer to the output object where the result datum will be set.</param>
        public static unsafe void SetDatumResult(IntPtr resultDatum, bool isNull, IntPtr output, int offset, uint oid)
        {
            if (pldotnet_SetResult(output, offset, resultDatum, isNull, oid) != 0)
            {
                throw new SystemException("Error received trying to set output datum");
            }
        }
    }
}
