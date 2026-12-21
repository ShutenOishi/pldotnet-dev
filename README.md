![PL.NET LOGO](./PL-NET_LOGO.png)

# PL/.NET

This verification branch targets **C# only** on PostgreSQL 19 and .NET 11.
See the [Windows build and smoke tests](docs/windows-support.md) for setup,
the supported SPI API, and limitations. The upstream guides and benchmark
results describe the original 2024 release.

## Usage examples

Here is an example that returns a set of records in C#:

```sql
CREATE OR REPLACE FUNCTION dynamic_record_generator_srf(lim INT8)
RETURNS SETOF record
AS $$
    var upperLimit = lim.HasValue ? lim : System.Int32.MaxValue;
    for(long i=0;i<upperLimit;i++){ yield return new object?[] { i, $"Number is {i}" }; }
$$ LANGUAGE plcsharp;
select * from dynamic_record_generator_srf(10) as record(a int8, b text);
```

See `tests/csharp` for more examples.

## Major features

PL/.NET supports C# functions and procedures, anonymous blocks, IN/OUT/INOUT
arguments, iterators returning sets, records, table functions and triggers.
Row triggers can inspect old and new values and rewrite rows where PostgreSQL
permits it.

## Data type support

We support 36 PostgreSQL types, with all mapped to their NPGSQL-standard
dotnet types.  The only notable exceptions are multirange, enum, and
struct types, all of which we hope to add in the future.  All datatypes
are nullable, have full array support.

| PostgreSQL type  | Dotnet type                      |
|------------------|----------------------------------|
| BitString        | BitArray                         |
| Bool             | bool                             |
| Box              | NpgsqlBox                        |
| Bytea            | byte[]                           |
| Cidr             | (IPAddress Address, int Netmask) |
| Circle           | NpgsqlCircle                     |
| Date             | DateOnly                         |
| DateRange        | DateOnly, DateHandler            |
| Double           | double                           |
| Float            | float                            |
| Inet             | (IPAddress Address, int Netmask) |
| Interval         | NpgsqlInterval                   |
| Int              | int                              |
| IntRange         | int, IntHandler                  |
| Json             | string                           |
| Line             | NpgsqlLine                       |
| LineSegment      | NpgsqlLSeg                       |
| Long             | long                             |
| LongRange        | long, LongHandler                |
| Macaddr8         | PhysicalAddress                  |
| Macaddr          | PhysicalAddress                  |
| Money            | decimal                          |
| Path             | NpgsqlPath                       |
| Point            | NpgsqlPoint                      |
| Polygon          | NpgsqlPolygon                    |
| Record           | object[]                         |
| Short            | short                            |
| String           | string                           |
| Timestamp        | DateTime                         |
| TimestampRange   | DateTime, TimestampHandler       |
| TimestampTz      | DateTime                         |
| TimestampTzRange | DateTime, TimestampTzHandler     |
| Time             | TimeOnly                         |
| TimeTz           | DateTimeOffset                   |
| Uuid             | Guid                             |
| VarBitString     | BitArray                         |

## SPI

Use `Spi.ExecuteScalar(cmd)` or `Spi.ExecuteReader(cmd)` with an Npgsql
command to run SQL in the current PostgreSQL session. Generated C# also
provides a synchronous compatibility API for earlier server-side examples.
See the [SPI example and limitations](docs/windows-support.md#in-process-sql)
and the [C# SPI regression tests](tests/csharp/testspi.sql).

Here are our currently tested SPI operations:

- Data Manipulation Language (DML) Operations
    - Select
    - Insert
    - Update
    - Delete
- Data Definition Language (DDL) Operations
    - Create Table
    - Alter Table
    - Drop Table
    - Truncate
    - Create Index
    - Drop Index
    - Create View
    - Drop View
    - Create Function
    - Call Function
    - Drop Function
    - Create Procedure
    - Call Procedure
    - Drop Procedure
- Transaction Control
    - Begin Transaction
    - Commit
    - Rollback
- Supported Data Types
    - Basic types
    - Array types
    - Record

## Getting started

Follow the [build and verification guide](docs/windows-support.md).
The GitHub Actions workflow tests a clean Windows x64 installation.
The C# language runs with the server account's privileges. Restrict its
use to trusted authors.
