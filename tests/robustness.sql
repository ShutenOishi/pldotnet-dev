\set ON_ERROR_STOP on
CREATE OR REPLACE FUNCTION managed_wait(mode int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    if (mode == 3)
    {
        using var cancel = new NpgsqlCommand("SELECT pg_cancel_backend(pg_backend_pid())");
        cancel.ExecuteScalar();
    }
    if (mode is 1 or 3)
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalSeconds < 5)
        {
            Thread.Sleep(1);
            Spi.ThrowIfCancellationRequested();
        }
    }
    if (mode == 2)
    {
        using var cmd = new NpgsqlCommand("SELECT 1 FROM pg_sleep(5)");
        try { cmd.ExecuteScalar(); }
        catch (PostgresException e) when (e.SqlState == "57014") { return -1; }
    }
    return 42;
$$;
SELECT managed_wait(0);
SET statement_timeout = '250ms';
DO $test$
BEGIN
    PERFORM managed_wait(1);
    RAISE EXCEPTION 'missed managed timeout';
EXCEPTION WHEN query_canceled THEN
    RAISE NOTICE 'PASS managed statement timeout 57014';
END
$test$;
DO $test$
BEGIN
    PERFORM managed_wait(2);
    RAISE EXCEPTION 'SPI swallowed timeout';
EXCEPTION WHEN query_canceled THEN
    RAISE NOTICE 'PASS SPI timeout 57014';
END
$test$;
RESET statement_timeout;
DO $test$
BEGIN
    PERFORM managed_wait(3);
    RAISE EXCEPTION 'missed cancel';
EXCEPTION WHEN query_canceled THEN
    RAISE NOTICE 'PASS user cancellation 57014';
END
$test$;

BEGIN;
CREATE TEMP TABLE err_probe (id integer CONSTRAINT probe_key PRIMARY KEY);
INSERT INTO err_probe VALUES (1);
-- A SELECT can write before failing. C# must see the pre-statement state
-- immediately after catching the error, including on a plan hit.
CREATE FUNCTION write_then_fail() RETURNS int LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO err_probe VALUES (2);
    RAISE division_by_zero;
END
$$;
DO $$
    using var fail = new NpgsqlCommand("SELECT write_then_fail()");
    using var check = new NpgsqlCommand("SELECT count(*)::int FROM err_probe");
    for (int i = 0; i < 2; ++i)
    {
        try { fail.ExecuteScalar(); throw new Exception("missed SELECT error"); }
        catch (PostgresException e) when (e.SqlState == "22012") { }
        if ((int)check.ExecuteScalar()! != 1) throw new Exception("failed SELECT left a write");
    }
$$ LANGUAGE plcsharp;
CREATE FUNCTION test_limits() RETURNS int LANGUAGE plcsharp AS $$
    using var duplicate = new NpgsqlCommand("INSERT INTO err_probe VALUES (1)");
    try { duplicate.ExecuteNonQuery(); }
    catch (PostgresException e) when (e.SqlState == "23505" && e.TableName == "err_probe"
        && e.ConstraintName == "probe_key" && e.Detail != null)
    {
        using var many = new NpgsqlCommand("INSERT INTO err_probe VALUES (2),(3),(4) RETURNING id");
        try { many.ExecuteNonQuery(); }
        catch (PostgresException limit) when (limit.SqlState == "54000")
        {
            using var c = new NpgsqlCommand("SELECT count(*)::int FROM err_probe");
            return (int)c.ExecuteScalar()!;
        }
    }
    return -1;
$$;
SET LOCAL pldotnet.max_spi_rows = 2;
DO $test$
BEGIN
    IF test_limits() IS DISTINCT FROM 1 OR managed_wait(0) <> 42 THEN
        RAISE EXCEPTION 'failed error recovery or row limit';
    END IF;
    RAISE NOTICE 'PASS structured constraint error, row limit and rollback';
END
$test$;
CREATE FUNCTION test_error() RETURNS int LANGUAGE plcsharp AS $$
    using var cmd = new NpgsqlCommand("SELECT 1/0");
    return (int)cmd.ExecuteScalar()!;
$$;
DO $test$
BEGIN
    PERFORM test_error();
    RAISE EXCEPTION 'missing division error';
EXCEPTION WHEN division_by_zero THEN
    RAISE NOTICE 'PASS uncaught SPI SQLSTATE 22012';
END
$test$;

-- Cross the local argument buffer boundary with nullable inputs. Each SRF
-- invocation owns its enumerator, including when the executor stops early.
CREATE FUNCTION wide_series(a int,b int,c int,d int,e int,f int,g int,h int,i int)
RETURNS SETOF int LANGUAGE plcsharp AS $$
    yield return a + b + c + d + e + f + g + h;
    yield return i;
$$;
DO $test$
BEGIN
    IF ARRAY(SELECT wide_series(1,2,3,4,5,6,7,8,9) LIMIT 1) IS DISTINCT FROM ARRAY[36]
       OR ARRAY(SELECT wide_series(1,2,3,4,5,6,7,8,NULL)) IS DISTINCT FROM ARRAY[36,NULL]
       OR ARRAY(SELECT wide_series(NULL,2,3,4,5,6,7,8,-9)) IS DISTINCT FROM ARRAY[NULL,-9] THEN
        RAISE EXCEPTION 'wide SQL arguments or nullable SRF results failed';
    END IF;
END
$test$;

CREATE TEMP TABLE single_column (i int);
CREATE FUNCTION fill_column() RETURNS trigger LANGUAGE plcsharp AS $$
    tg.NewRow[0] = (int?)tg.NewRow[0] ?? 42;
    return ReturnMode.TriggerModify;
$$;
CREATE TRIGGER fill_column BEFORE INSERT ON single_column FOR EACH ROW EXECUTE FUNCTION fill_column();
INSERT INTO single_column VALUES (NULL), (-1);
DO $test$
BEGIN
    IF (SELECT sum(i) FROM single_column) IS DISTINCT FROM 41 THEN
        RAISE EXCEPTION 'single-column trigger result failed';
    END IF;
END
$test$;

-- Exercise both sides of the SPI scratch-buffer limit, typed NULLs and
-- column names after another command has used the same backend.
DO $$
    foreach (int width in new[] { 1, 16, 17, 64, 65 })
    {
        string columns = string.Join(", ", Enumerable.Range(1, width).Select(i => "$" + i + " AS c" + i));
        using var cmd = new Npgsql.NpgsqlCommand("SELECT " + columns);
        for (int i = 1; i <= width; i++)
            cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, i == 1 ? DBNull.Value : (object)(-i));
        using var reader = Spi.ExecuteReader(cmd);
        using var other = new NpgsqlCommand("SELECT '@p;'::text; SELECT @p::int /* ; */");
        other.Parameters.AddWithValue("p", NpgsqlDbType.Integer, 42);
        using var nested = other.ExecuteReader();
        if (!nested.Read() || nested.GetString(0) != "@p;" || !nested.NextResult()
            || !nested.Read() || nested.GetInt32(0) != 42 || nested.NextResult())
            throw new Exception("SQL parameter or statement splitting failed");
        if (!reader.Read() || reader.FieldCount != width || !reader.IsDBNull(0)
            || reader.GetName(width - 1) != "c" + width
            || (width > 1 && reader.GetInt32(width - 1) != -width) || reader.Read())
            throw new Exception("SPI did not preserve the buffered row");
    }
    foreach (string sql in new[] { " ", "SELECT 1\0", "SELECT @n;\0" })
    {
        using var invalid = new NpgsqlCommand(sql);
        try { invalid.ExecuteScalar(); throw new Exception("invalid SQL accepted"); }
        catch (ArgumentException) { }
    }
$$ LANGUAGE plcsharp;

SET LOCAL pldotnet.max_spi_rows = 513;
DO $$
    using var command = new NpgsqlCommand(
        "SELECT i, CASE WHEN i % 2 = 0 THEN -i END, i::text FROM generate_series(1,513) i");
    using var reader = command.ExecuteReader();
    using var empty = new NpgsqlCommand("SELECT FROM generate_series(1,2)");
    using var zero = empty.ExecuteReader();
    if (zero.FieldCount != 0 || !zero.HasRows || !zero.Read() || !zero.Read() || zero.Read())
        throw new Exception("zero-column row count");
    object[] pair = new object[2];
    for (int i = 1; i <= 513; ++i)
    {
        if (!reader.Read() || reader.GetValues(pair) != 2 || (int)pair[0] != i
            || !Equals(pair[1], i % 2 == 0 ? (object)(-i) : DBNull.Value)
            || reader.GetString(2) != i.ToString()) throw new Exception("buffered row " + i);
        if (i == 2)
        {
            foreach (int col in new[] { -1, 3 })
            {
                try { reader.GetValue(col); throw new Exception("read across row boundary"); }
                catch (IndexOutOfRangeException) { }
            }
        }
    }
    if (reader.Read() || !Equals(command.ExecuteScalar(), 1)) throw new Exception("scalar fallback");
$$ LANGUAGE plcsharp;

-- All-integer results use typed storage. Cover batches, nullable cells,
-- partial copies, extreme signed values and reads after another command.
DO $$
    using var reader = Spi.ExecuteReader(
        "SELECT i AS id, CASE WHEN i % 2 = 1 THEN -i END, '-2147483648'::int, 2147483647 " +
        "FROM generate_series(1,513) i");
    if (!Equals(Spi.ExecuteScalar("SELECT 42"), 42)) throw new Exception("nested scalar");
    object[] pair = new object[2];
    for (int i = 1; i <= 513; ++i)
    {
        int? expected = i % 2 == 1 ? -i : null;
        if (!reader.Read() || reader.GetInt32(0) != i || reader.GetFieldValue<int>(0) != i ||
            !Equals(reader["id"], i) || reader.GetValues(pair) != 2 || !Equals(pair[0], i) ||
            !Equals(pair[1], (object?)expected ?? DBNull.Value) || reader.IsDBNull(1) != !expected.HasValue ||
            reader.GetFieldValue<int?>(1) != expected || reader.GetInt32(2) != int.MinValue ||
            reader.GetInt32(3) != int.MaxValue)
            throw new Exception("typed integer row " + i);
        if (i == 2)
        {
            try { reader.GetInt32(1); throw new Exception("NULL became an integer"); }
            catch (InvalidCastException) { }
            try { reader.GetInt32(4); throw new Exception("read into next row"); }
            catch (IndexOutOfRangeException) { }
        }
    }
    if (reader.Read()) throw new Exception("unexpected integer row");
    try { reader.GetValues(pair); throw new Exception("read past last row"); }
    catch (IndexOutOfRangeException) { }
$$ LANGUAGE plcsharp;

-- Exercise the one-column INT4 reader on either side of its small-result path.
DO $$
    foreach (int n in new[] { 0, 1, 2, 3, 10, 63, 64, 65 })
    foreach (bool nullTail in new[] { false, true })
    {
        using var command = new NpgsqlCommand(
            "SELECT CASE WHEN i % 5 = 0 OR (i = $1 AND $2) THEN NULL " +
            "WHEN i = 1 THEN '-2147483648'::int WHEN i = 2 THEN 2147483647 ELSE -i END AS amount " +
            "FROM generate_series(1,$1) i ORDER BY i");
        command.Parameters.AddWithValue(NpgsqlDbType.Integer, n);
        command.Parameters.AddWithValue(NpgsqlDbType.Boolean, nullTail);
        using var reader = Spi.ExecuteReader(command);
        if (reader.FieldCount != 1 || reader.GetName(0) != "amount" || reader.GetOrdinal("AMOUNT") != 0
            || reader.GetFieldType(0) != typeof(int) || reader.HasRows != (n != 0))
            throw new Exception("small INT4 reader metadata: " + n);

        var copy = new object[2];
        int i = 0;
        while (reader.Read())
        {
            ++i;
            int? expected = i % 5 == 0 || (nullTail && i == n) ? null
                : i == 1 ? int.MinValue : i == 2 ? int.MaxValue : -i;
            object value = (object?)expected ?? DBNull.Value;
            copy[1] = "untouched";
            if (reader.IsDBNull(0) != !expected.HasValue || reader.GetFieldValue<int?>(0) != expected
                || !Equals(reader.GetValue(0), value) || reader.GetValues(copy) != 1
                || !Equals(copy[0], value) || !Equals(copy[1], "untouched"))
                throw new Exception("small INT4 reader value: " + i + " of " + n);
            if (expected.HasValue)
            {
                if (reader.GetInt32(0) != expected.Value)
                    throw new Exception("small INT4 typed reader value");
            }
            else
            {
                try { reader.GetInt32(0); throw new Exception("small INT4 accepted NULL as int"); }
                catch (InvalidCastException) { }
            }
            if (i == 1)
            {
                try { reader.GetInt32(1); throw new Exception("small INT4 read past field"); }
                catch (IndexOutOfRangeException) { }
                if (!Equals(Spi.ExecuteScalar("SELECT 42"), 42))
                    throw new Exception("nested scalar with small INT4 reader open");
            }
        }
        if (i != n || reader.NextResult()) throw new Exception("small INT4 reader result shape: " + n);
    }
    Elog.Notice("PASS small INT4 reader: 16 row-count/NULL cases, nested SPI, signed bounds and typed values");
$$ LANGUAGE plcsharp;

CREATE FUNCTION test_pooled(s text) RETURNS text LANGUAGE plcsharp STRICT AS $$
    return s;
$$;
DO $test$
BEGIN
    IF test_pooled(repeat('世界', 5000)) IS DISTINCT FROM repeat('世界', 5000)
       OR test_pooled('') IS DISTINCT FROM '' THEN
        RAISE EXCEPTION 'UTF-8 conversion failed';
    END IF;
END
$test$;
DO $$
    bool blocked = Task.Run(() =>
    {
        try { using var c = new SpiConnection(); c.Open(); return false; }
        catch (InvalidOperationException) { return true; }
    }).GetAwaiter().GetResult();
    if (!blocked) throw new Exception("SPI accepted a worker thread");
    Elog.Notice("PASS backend thread restriction");
$$ LANGUAGE plcsharp;
SET LOCAL pldotnet.max_cached_functions = 1;
DO $test$
BEGIN
    EXECUTE 'CREATE FUNCTION over_limit() RETURNS int LANGUAGE plcsharp AS ''return 1;''';
    RAISE EXCEPTION 'cache limit ignored';
EXCEPTION WHEN program_limit_exceeded THEN
    RAISE NOTICE 'PASS cache limit';
END
$test$;
ROLLBACK;

BEGIN;
CREATE FUNCTION text_choose(a text, b text, take_b boolean) RETURNS text LANGUAGE plcsharp AS $$
    return take_b == true ? b : take_b == false ? a : a + b;
$$;
DO $test$
DECLARE long_text text := repeat('世界🙂', 4000);
BEGIN
    IF text_choose(NULL, long_text, true) IS DISTINCT FROM long_text OR
       text_choose('abc', NULL, true) IS NOT NULL OR
       text_choose('', NULL, false) IS DISTINCT FROM '' OR
       text_choose('π', long_text, NULL) IS DISTINCT FROM 'π' || long_text THEN
        RAISE EXCEPTION 'returned text or direct UTF-8 output changed';
    END IF;
END
$test$;
ROLLBACK;

BEGIN;
CREATE FUNCTION text_bytes(s text) RETURNS integer STRICT LANGUAGE plcsharp AS $$
    // plcsharp-utf8
    return s.Length;
$$;
CREATE FUNCTION text_slice(a text, b text, mode int) RETURNS text STRICT LANGUAGE plcsharp AS $$
    // plcsharp-utf8
    if (mode == 1) return b;
    if (mode == 2) return a[1..];
    if (mode == 3) return "世界"u8;
    if (mode == 4) return "a\0b"u8;
    return a;
$$;
CREATE TEMP TABLE utf8_input (s text);
ALTER TABLE utf8_input ALTER COLUMN s SET STORAGE EXTERNAL;
INSERT INTO utf8_input VALUES ('x' || repeat('世界🙂', 4000));
DO $test$
BEGIN
    IF text_bytes('🙂π') IS DISTINCT FROM 6 OR text_bytes(NULL) IS NOT NULL
       OR text_slice('a', '界', 1) IS DISTINCT FROM '界'
       OR text_slice('x', '', 2) IS DISTINCT FROM ''
       OR text_slice('', '', 3) IS DISTINCT FROM '世界'
       OR EXISTS (SELECT FROM utf8_input WHERE text_slice(s,'',0) IS DISTINCT FROM s
                  OR text_slice(s,'',2) IS DISTINCT FROM substr(s,2)) THEN
        RAISE EXCEPTION 'UTF-8 span conversion failed';
    END IF;
    BEGIN
        PERFORM text_slice('界', '', 2);
        RAISE EXCEPTION 'accepted partial UTF-8 character';
    EXCEPTION WHEN external_routine_exception THEN
        IF SQLERRM NOT LIKE '%valid UTF-8%' THEN RAISE; END IF;
    END;
    BEGIN
        PERFORM text_slice('', '', 4);
        RAISE EXCEPTION 'accepted embedded NUL';
    EXCEPTION WHEN external_routine_exception THEN
        IF SQLERRM NOT LIKE '%without NUL%' THEN RAISE; END IF;
    END;
    BEGIN
        CREATE FUNCTION bad_nullable(t text) RETURNS text LANGUAGE plcsharp AS $$
            // plcsharp-utf8
            return t;
        $$;
        RAISE EXCEPTION 'accepted nullable span';
    EXCEPTION WHEN invalid_function_definition THEN NULL;
    END;
    BEGIN
        CREATE FUNCTION bad_set(t text) RETURNS SETOF text STRICT LANGUAGE plcsharp AS $$
            // plcsharp-utf8
            yield return t;
        $$;
        RAISE EXCEPTION 'accepted iterator span';
    EXCEPTION WHEN invalid_function_definition THEN NULL;
    END;
END
$test$;
ROLLBACK;

BEGIN;
CREATE TEMP TABLE reader_counts (n int);
DO $$
    using var command = new NpgsqlCommand("INSERT INTO reader_counts VALUES (1),(2); " +
        "SELECT sum(n)::int FROM reader_counts; UPDATE reader_counts SET n = 3");
    using var rows = command.ExecuteReader();
    if (rows.RecordsAffected != 4 || rows.HasRows || rows.Read()
        || !rows.NextResult() || !rows.HasRows || !rows.Read() || rows.GetInt32(0) != 3
        || !rows.NextResult() || rows.HasRows || rows.NextResult() || rows.NextResult()
        || rows.FieldCount != 0 || rows.RecordsAffected != 4)
        throw new Exception("multiple results or affected-row count");
    using var single = Spi.ExecuteReader("SELECT 42");
    if (!single.Read() || single.GetInt32(0) != 42 || single.NextResult() || single.Read())
        throw new Exception("single result exhausted");
    single.Close();
    if (!single.IsClosed || single.HasRows || single.FieldCount != 0 || single.NextResult())
        throw new Exception("closed reader");
    using var conn = new SpiConnection();
    conn.Open();
    using var empty = conn.CreateBatch().ExecuteReader();
    if (empty.HasRows || empty.Read() || empty.NextResult() || empty.RecordsAffected != 0)
        throw new Exception("empty batch");
$$ LANGUAGE plcsharp;
ROLLBACK;

-- Drivers can suppress warnings. Compilation diagnostics must travel with
-- SQLSTATE 42P13, including when a different failure preceded this one.
BEGIN;
SET LOCAL client_min_messages = error;
DO $test$
DECLARE detail text;
BEGIN
    BEGIN
        CREATE FUNCTION bad_variadic(VARIADIC vals int[]) RETURNS int LANGUAGE plcsharp AS 'return 0;';
        RAISE EXCEPTION 'unsupported VARIADIC accepted';
    EXCEPTION WHEN invalid_function_definition THEN
        GET STACKED DIAGNOSTICS detail = PG_EXCEPTION_HINT;
        IF SQLERRM NOT LIKE '%bad_variadic%VARIADIC%' OR detail NOT LIKE '%array%' THEN RAISE; END IF;
    END;
    BEGIN
        CREATE FUNCTION duplicate_cs(x int, "@x" int) RETURNS int LANGUAGE plcsharp AS 'return 0;';
        RAISE EXCEPTION 'accepted duplicate C# argument names';
    EXCEPTION WHEN invalid_function_definition THEN NULL;
    END;
    BEGIN
        CREATE FUNCTION duplicate_default(int, arg1 int) RETURNS int LANGUAGE plcsharp AS 'return 0;';
        RAISE EXCEPTION 'accepted collision with an unnamed argument';
    EXCEPTION WHEN invalid_function_definition THEN NULL;
    END;
    BEGIN
        CREATE FUNCTION bad_tab(U&"two\0009words" int) RETURNS int LANGUAGE plcsharp AS 'return 0;';
        RAISE EXCEPTION 'accepted a tab in an argument name';
    EXCEPTION WHEN invalid_function_definition THEN
        IF SQLERRM NOT LIKE '%argument name%' THEN RAISE; END IF;
    END;
    BEGIN
        CREATE FUNCTION bad_cs() RETURNS int LANGUAGE plcsharp AS 'return missing_name;';
        RAISE EXCEPTION 'invalid C# accepted';
    EXCEPTION WHEN invalid_function_definition THEN
        GET STACKED DIAGNOSTICS detail = PG_EXCEPTION_DETAIL;
        IF SQLERRM NOT LIKE '%bad_cs%' OR detail NOT LIKE '%function.cs(1,%CS0103%missing_name%' THEN
            RAISE;
        END IF;
    END;
    BEGIN
        CREATE FUNCTION bad_param(v numeric) RETURNS int LANGUAGE plcsharp AS 'return 0;';
        RAISE EXCEPTION 'unsupported parameter accepted';
    EXCEPTION WHEN invalid_function_definition THEN
        GET STACKED DIAGNOSTICS detail = PG_EXCEPTION_DETAIL;
        IF SQLERRM NOT LIKE '%bad_param%' OR detail NOT LIKE '%NUMERICOID%' OR detail LIKE '%missing_name%' THEN
            RAISE;
        END IF;
    END;
END
$test$;
ROLLBACK;

BEGIN;
CREATE FUNCTION "double"("event" int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    return @event * 2;
$$;
CREATE FUNCTION "class"("new" int) RETURNS TABLE("int" integer, "string" text)
STRICT LANGUAGE plcsharp AS $$
    yield return (@new, "ok");
$$;
CREATE FUNCTION "params"(IN "base" int, OUT "object" int) LANGUAGE plcsharp AS $$
    @object = @base + 1;
$$;
CREATE FUNCTION "ref"(INOUT "this" int, "π" int) LANGUAGE plcsharp AS $$
    @this += π;
$$;
CREATE FUNCTION "@return"(int, "@in" int) RETURNS int STRICT LANGUAGE plcsharp AS $$
    return arg1 + @in;
$$;
CREATE FUNCTION "delegate"() RETURNS trigger LANGUAGE plcsharp AS $$
    return (int)tg.NewRow[0] == 0 ? ReturnMode.TriggerSkip : ReturnMode.Normal;
$$;
CREATE TEMP TABLE keyword_rows (n int);
CREATE TRIGGER keyword_trigger BEFORE INSERT ON keyword_rows
    FOR EACH ROW EXECUTE FUNCTION "delegate"();
INSERT INTO keyword_rows VALUES (0), (42);
DO $test$
BEGIN
    IF "double"(21) IS DISTINCT FROM 42 OR "params"(41) IS DISTINCT FROM 42 OR
       "ref"(40, 2) IS DISTINCT FROM 42 OR "@return"(40, 2) IS DISTINCT FROM 42 OR
       (SELECT n FROM keyword_rows) IS DISTINCT FROM 42 OR
       NOT EXISTS (SELECT FROM "class"(42) WHERE "int" = 42 AND "string" = 'ok') THEN
        RAISE EXCEPTION 'C# keyword identifiers';
    END IF;
    BEGIN
        CREATE FUNCTION bad_name("two words" int) RETURNS int LANGUAGE plcsharp AS 'return 0;';
        RAISE EXCEPTION 'accepted a space in an argument name';
    EXCEPTION WHEN invalid_function_definition THEN
        IF SQLERRM NOT LIKE '%two words%' THEN RAISE; END IF;
    END;
END
$test$;
ROLLBACK;
