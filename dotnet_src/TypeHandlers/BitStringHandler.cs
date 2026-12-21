// <copyright file="BitStringHandler.cs" company="Brick Abode">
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
using System.Collections;
using System.Runtime.InteropServices;
using PlDotNET.Common;

namespace PlDotNET.Handler
{
    /// <summary>
    /// A type handler for the PostgreSQL var bit string data type.
    /// </summary>
    /// <remarks>
    /// See https://www.postgresql.org/docs/current/static/datatype-bit.html.
    /// </remarks>
    [OIDHandler(OID.VARBITOID, OID.VARBITARRAYOID)]
    public class VarBitStringHandler : ObjectTypeHandler<BitArray>
    {
        public VarBitStringHandler()
        {
            this.ElementOID = OID.VARBITOID;
            this.ArrayOID = OID.VARBITARRAYOID;
        }

        /// <summary>
        /// C function declared in pldotnet_conversions.h.
        /// See ::pldotnet_GetDatumVarBitAttributes().
        /// </summary>
        [DllImport("pldotnet")]
        public static extern unsafe void pldotnet_GetDatumVarBitAttributes(IntPtr datum, ref int len, ref byte* dat);

        /// <summary>
        /// C function declared in pldotnet_conversions.h.
        /// See ::pldotnet_CreateDatumVarBit().
        /// </summary>
        [DllImport("pldotnet")]
        public static extern IntPtr pldotnet_CreateDatumVarBit(int len, byte[] dat);

        /// <summary>
        /// Creates a BitArray object from a PostgreSQL bit string data type.
        /// </summary>
        public static unsafe BitArray CreateBitArray(IntPtr datum)
        {
            int bitLen = 0;
            byte* bitDat = null;
            pldotnet_GetDatumVarBitAttributes(datum, ref bitLen, ref bitDat);

            var result = new BitArray(bitLen);
            for (int i = 0; i < bitLen; ++i)
                result[i] = (bitDat[i / 8] & (0x80 >> (i % 8))) != 0;

            return result;
        }

        /// <summary>
        /// Creates a PostgreSQL bit string data type from a BitArray object.
        /// </summary>
        public static IntPtr CreateDatum(BitArray value)
        {
            int bitLen = value.Length;
            int byteLen = (bitLen / 8) + ((bitLen % 8) > 0 ? 1 : 0);

            var bytes = new byte[byteLen];
            for (int i = 0; i < bitLen; ++i)
                if (value[i]) bytes[i / 8] |= (byte)(0x80 >> (i % 8));

            return RequireDatum(pldotnet_CreateDatumVarBit(bitLen, bytes));
        }

        /// <inheritdoc />
        public override BitArray InputValue(IntPtr datum)
        {
            return CreateBitArray(datum);
        }

        /// <inheritdoc />
        public override IntPtr OutputValue(BitArray value)
        {
            return CreateDatum(value);
        }
    }

    /// <summary>
    /// A type handler for the PostgreSQL bit string data type.
    /// </summary>
    /// <remarks>
    /// See https://www.postgresql.org/docs/current/static/datatype-bit.html.
    /// </remarks>
    [OIDHandler(OID.BITOID, OID.BITARRAYOID)]
    public class BitStringHandler : ObjectTypeHandler<BitArray>
    {
        public BitStringHandler()
        {
            this.ElementOID = OID.BITOID;
            this.ArrayOID = OID.BITARRAYOID;
        }

        /// <inheritdoc />
        public override BitArray InputValue(IntPtr datum)
        {
            return VarBitStringHandler.CreateBitArray(datum);
        }

        /// <inheritdoc />
        public override IntPtr OutputValue(BitArray value)
        {
            return VarBitStringHandler.CreateDatum(value);
        }
    }
}