using System;
using NpgsqlTypes;

namespace PlDotNET.Common;

public static class NpgsqlHelper
{
    // Npgsql's public enum is not an OID. Keep both OIDs explicit, including
    // ranges whose array OID cannot be derived from the element's value.
    public static uint FindOid(NpgsqlDbType type)
    {
        (OID scalar, OID array) = (type & ~NpgsqlDbType.Array) switch
        {
            NpgsqlDbType.Boolean => (OID.BOOLOID, OID.BOOLARRAYOID),
            NpgsqlDbType.Smallint => (OID.INT2OID, OID.INT2ARRAYOID),
            NpgsqlDbType.Integer => (OID.INT4OID, OID.INT4ARRAYOID),
            NpgsqlDbType.Bigint => (OID.INT8OID, OID.INT8ARRAYOID),
            NpgsqlDbType.Real => (OID.FLOAT4OID, OID.FLOAT4ARRAYOID),
            NpgsqlDbType.Double => (OID.FLOAT8OID, OID.FLOAT8ARRAYOID),
            NpgsqlDbType.Point => (OID.POINTOID, OID.POINTARRAYOID),
            NpgsqlDbType.Line => (OID.LINEOID, OID.LINEARRAYOID),
            NpgsqlDbType.LSeg => (OID.LSEGOID, OID.LSEGARRAYOID),
            NpgsqlDbType.Box => (OID.BOXOID, OID.BOXARRAYOID),
            NpgsqlDbType.Polygon => (OID.POLYGONOID, OID.POLYGONARRAYOID),
            NpgsqlDbType.Path => (OID.PATHOID, OID.PATHARRAYOID),
            NpgsqlDbType.Circle => (OID.CIRCLEOID, OID.CIRCLEARRAYOID),
            NpgsqlDbType.Text => (OID.TEXTOID, OID.TEXTARRAYOID),
            NpgsqlDbType.Char => (OID.BPCHAROID, OID.BPCHARARRAYOID),
            NpgsqlDbType.Varchar => (OID.VARCHAROID, OID.VARCHARARRAYOID),
            NpgsqlDbType.Bytea => (OID.BYTEAOID, OID.BYTEAARRAYOID),
            NpgsqlDbType.Date => (OID.DATEOID, OID.DATEARRAYOID),
            NpgsqlDbType.Time => (OID.TIMEOID, OID.TIMEARRAYOID),
            NpgsqlDbType.TimeTz => (OID.TIMETZOID, OID.TIMETZARRAYOID),
            NpgsqlDbType.Timestamp => (OID.TIMESTAMPOID, OID.TIMESTAMPARRAYOID),
            NpgsqlDbType.TimestampTz => (OID.TIMESTAMPTZOID, OID.TIMESTAMPTZARRAYOID),
            NpgsqlDbType.Interval => (OID.INTERVALOID, OID.INTERVALARRAYOID),
            NpgsqlDbType.MacAddr => (OID.MACADDROID, OID.MACADDRARRAYOID),
            NpgsqlDbType.MacAddr8 => (OID.MACADDR8OID, OID.MACADDR8ARRAYOID),
            NpgsqlDbType.Inet => (OID.INETOID, OID.INETARRAYOID),
            NpgsqlDbType.Cidr => (OID.CIDROID, OID.CIDRARRAYOID),
            NpgsqlDbType.Money => (OID.MONEYOID, OID.MONEYARRAYOID),
            NpgsqlDbType.Bit => (OID.BITOID, OID.BITARRAYOID),
            NpgsqlDbType.Varbit => (OID.VARBITOID, OID.VARBITARRAYOID),
            NpgsqlDbType.Xml => (OID.XMLOID, OID.XMLARRAYOID),
            NpgsqlDbType.Json => (OID.JSONOID, OID.JSONARRAYOID),
            NpgsqlDbType.Uuid => (OID.UUIDOID, OID.UUIDARRAYOID),
            NpgsqlDbType.IntegerRange => (OID.INT4RANGEOID, OID.INT4RANGEARRAYOID),
            NpgsqlDbType.BigIntRange => (OID.INT8RANGEOID, OID.INT8RANGEARRAYOID),
            NpgsqlDbType.TimestampRange => (OID.TSRANGEOID, OID.TSRANGEARRAYOID),
            NpgsqlDbType.TimestampTzRange => (OID.TSTZRANGEOID, OID.TSTZRANGEARRAYOID),
            NpgsqlDbType.DateRange => (OID.DATERANGEOID, OID.DATERANGEARRAYOID),
            _ => throw new NotSupportedException($"No PL/.NET type handler for {type}."),
        };
        return (uint)((type & NpgsqlDbType.Array) != 0 ? array : scalar);
    }
}
