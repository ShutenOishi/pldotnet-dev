// <copyright file="StringHandler.cs" company="Brick Abode">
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
using System.Text;
using System.Text.Unicode;
using PlDotNET.Common;

namespace PlDotNET.Handler
{
    /// <summary>
    /// A type handler for PostgreSQL character data types (text, char, varchar, xml).
    /// </summary>
    /// <remarks>
    /// See https://www.postgresql.org/docs/current/datatype-character.html.
    /// </remarks>
    public class StringHandler : ObjectTypeHandler<string>
    {
        /// <summary>
        /// C function declared in pldotnet_conversions.h.
        /// See ::pldotnet_GetDatumTextAttributes().
        /// </summary>
        [DllImport("pldotnet")]
        public static extern unsafe void pldotnet_GetDatumTextAttributes(IntPtr datum, ref int len, ref byte* buf);

        /// <summary>
        /// C function declared in pldotnet_conversions.h.
        /// See ::pldotnet_GetDatumCharAttributes().
        /// </summary>
        [DllImport("pldotnet")]
        public static extern unsafe void pldotnet_GetDatumCharAttributes(IntPtr datum, ref int len, ref byte* buf);

        /// <summary>
        /// C function declared in pldotnet_conversions.h.
        /// See ::pldotnet_GetDatumVarCharAttributes().
        /// </summary>
        [DllImport("pldotnet")]
        public static extern unsafe void pldotnet_GetDatumVarCharAttributes(IntPtr datum, ref int len, ref byte* buf);

        /// <summary>
        /// C function declared in pldotnet_conversions.h.
        /// See ::pldotnet_GetDatumXmlAttributes().
        /// </summary>
        [DllImport("pldotnet")]
        public static extern unsafe void pldotnet_GetDatumXmlAttributes(IntPtr datum, ref int len, ref byte* buf);

        /// <inheritdoc />
        public override unsafe string InputValue(IntPtr datum)
        {
            int strlen = 0;
            byte* str_p = null;
            switch ((int)this.ElementOID)
            {
                case (int)OID.TEXTOID:
                    pldotnet_GetDatumTextAttributes(datum, ref strlen, ref str_p);
                    break;
                case (int)OID.BPCHAROID:
                    pldotnet_GetDatumCharAttributes(datum, ref strlen, ref str_p);
                    break;
                case (int)OID.VARCHAROID:
                    pldotnet_GetDatumVarCharAttributes(datum, ref strlen, ref str_p);
                    break;
                case (int)OID.XMLOID:
                    pldotnet_GetDatumXmlAttributes(datum, ref strlen, ref str_p);
                    break;
                default:
                    throw new NotImplementedException($"StringConstructors doesn't support {(OID)this.ElementOID}");
            }

            return Encoding.UTF8.GetString(str_p, strlen);
        }

        /// <inheritdoc />
        public override IntPtr OutputValue(string value) => WriteUtf8(value);

        [DllImport("pldotnet")]
        private static extern unsafe IntPtr pldotnet_AllocateText(int length, out byte* bytes);

        // Text, varchar, bpchar, XML and JSON share PostgreSQL's varlena layout.
        internal static unsafe IntPtr WriteUtf8(string value)
        {
            if (value.Contains('\0'))
                throw new ArgumentException("PostgreSQL text cannot contain NUL.");
            // Small strings can be encoded once into bounded scratch storage.
            // A UTF-16 code unit needs at most three bytes under the same UTF-8
            // replacement fallback; a surrogate pair needs four bytes total.
            if (value.Length <= 256)
            {
                Span<byte> scratch = stackalloc byte[value.Length * 3];
                int written = Encoding.UTF8.GetBytes(value, scratch);
                IntPtr shortDatum = AllocateText(written, out byte* shortBytes);
                scratch[..written].CopyTo(new Span<byte>(shortBytes, written));
                return shortDatum;
            }

            int length = Encoding.UTF8.GetByteCount(value);
            IntPtr datum = AllocateText(length, out byte* bytes);
            if (Encoding.UTF8.GetBytes(value, new Span<byte>(bytes, length)) != length)
                throw new InvalidOperationException("Unexpected UTF-8 length.");
            return datum;
        }

        protected static unsafe IntPtr AllocateText(int length, out byte* bytes)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(length, 0x3fffffff - 4);
            IntPtr datum = pldotnet_AllocateText(length, out bytes);
            return datum != 0 ? datum : throw new OutOfMemoryException("Cannot allocate PostgreSQL text.");
        }
    }

    /// <summary>
    /// A type handler for PostgreSQL character text data types.
    /// </summary>
    /// <remarks>
    /// See https://www.postgresql.org/docs/current/datatype-character.html.
    /// </remarks>
    [OIDHandler(OID.TEXTOID, OID.TEXTARRAYOID)]
    public class TextHandler : StringHandler
    {
        public TextHandler()
        {
            this.ElementOID = OID.TEXTOID;
            this.ArrayOID = OID.TEXTARRAYOID;
        }

        /// <summary>Borrow a non-null text argument for this scalar call only.</summary>
        public static unsafe ReadOnlySpan<byte> InputUtf8(IntPtr datum)
        {
            int length = 0;
            byte* bytes = null;
            pldotnet_GetDatumTextAttributes(datum, ref length, ref bytes);
            return new ReadOnlySpan<byte>(bytes, length);
        }

        /// <summary>Copy a validated UTF-8 result into PostgreSQL storage.</summary>
        public static unsafe IntPtr OutputUtf8(ReadOnlySpan<byte> value)
        {
            if (value.Contains((byte)0) || !Utf8.IsValid(value))
                throw new ArgumentException("PostgreSQL text requires valid UTF-8 without NUL.");
            IntPtr datum = AllocateText(value.Length, out byte* bytes);
            value.CopyTo(new Span<byte>(bytes, value.Length));
            return datum;
        }
    }

    /// <summary>
    /// A type handler for PostgreSQL character char data types.
    /// </summary>
    /// <remarks>
    /// See https://www.postgresql.org/docs/current/datatype-character.html.
    /// </remarks>
    [OIDHandler(OID.BPCHAROID, OID.BPCHARARRAYOID)]
    public class CharHandler : StringHandler
    {
        public CharHandler()
        {
            this.ElementOID = OID.BPCHAROID;
            this.ArrayOID = OID.BPCHARARRAYOID;
        }
    }

    /// <summary>
    /// A type handler for PostgreSQL character varchar data types.
    /// </summary>
    /// <remarks>
    /// See https://www.postgresql.org/docs/current/datatype-character.html.
    /// </remarks>
    [OIDHandler(OID.VARCHAROID, OID.VARCHARARRAYOID)]
    public class CharVaryingHandler : StringHandler
    {
        public CharVaryingHandler()
        {
            this.ElementOID = OID.VARCHAROID;
            this.ArrayOID = OID.VARCHARARRAYOID;
        }
    }

    /// <summary>
    /// A type handler for PostgreSQL character xml data types.
    /// </summary>
    /// <remarks>
    /// See https://www.postgresql.org/docs/current/datatype-xml.htm.
    /// </remarks>
    [OIDHandler(OID.XMLOID, OID.XMLARRAYOID)]
    public class XmlHandler : StringHandler
    {
        public XmlHandler()
        {
            this.ElementOID = OID.XMLOID;
            this.ArrayOID = OID.XMLARRAYOID;
        }
    }
}
