\set ON_ERROR_STOP on
\encoding UTF8
SELECT version();
CREATE EXTENSION pldotnet;
\if :{?runtime}
\else
\set runtime 11
\endif
\if :{?major}
\else
\set major 19
\endif
SELECT set_config('smoke.runtime', :'runtime', false);
SELECT set_config('smoke.major', :'major', false);

DO $$
    using var connection = new SpiConnection();
    connection.Open();
    if (!Equals(Spi.ExecuteScalar("SELECT current_setting('server_version_num')::int / 10000"),
                Version.Parse(connection.ServerVersion).Major))
        throw new Exception("SPI dialect does not match PostgreSQL");
$$ LANGUAGE plcsharp;

CREATE FUNCTION smoke_versions() RETURNS text AS $$
    return $".NET {Environment.Version}, Npgsql {typeof(NpgsqlParameter).Assembly.GetName().Version}";
$$ LANGUAGE plcsharp;
SELECT smoke_versions();

CREATE FUNCTION smoke_add(a integer, b integer) RETURNS integer AS $$
    return a + b;
$$ LANGUAGE plcsharp;

CREATE FUNCTION smoke_squares(integer) RETURNS SETOF integer AS $$
    for (int i = 1; i <= arg1; ++i)
        yield return i * i;
$$ LANGUAGE plcsharp STRICT;

CREATE FUNCTION smoke_time(t timestamp) RETURNS timestamp AS $$
    return t.AddSeconds(1);
$$ LANGUAGE plcsharp STRICT;

CREATE FUNCTION smoke_bits(b varbit) RETURNS varbit AS $$
    return b.Not();
$$ LANGUAGE plcsharp STRICT;

-- Both the table and its uncommitted rows are visible only to this session.
BEGIN;
CREATE TEMP TABLE probe (amount integer);
DO $$
    using var cmd = new NpgsqlCommand("INSERT INTO pg_temp.probe VALUES (19), (21)");
    if (cmd.ExecuteNonQuery() != 2)
        throw new Exception("expected two SPI inserts");
$$ LANGUAGE plcsharp;
CREATE FUNCTION smoke_spi(increment integer) RETURNS integer AS $$
    using var cmd = new Npgsql.NpgsqlCommand("SELECT sum(amount)::int + $1 FROM pg_temp.probe");
    cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, increment);
    return (int)Spi.ExecuteScalar(cmd);
$$ LANGUAGE plcsharp STRICT;

CREATE FUNCTION smoke_reader() RETURNS text AS $$
    using var source = NpgsqlMultiHostDataSource.Create();
    using var cmd = source.CreateCommand("SELECT @label::text AS tag, amount FROM pg_temp.probe ORDER BY amount");
    cmd.Parameters.AddWithValue("label", NpgsqlDbType.Text, "café");
    using var reader = cmd.ExecuteReader();
    string output = "";
    while (reader.Read())
        output += reader.GetString(reader.GetOrdinal("tag")) + reader.GetInt32(1);
    return output;
$$ LANGUAGE plcsharp;

CREATE FUNCTION smoke_recovery() RETURNS integer AS $$
    try
    {
        using var bad = new NpgsqlCommand("SELECT 1 / 0");
        bad.ExecuteScalar();
    }
    catch (PostgresException ex) when (ex.SqlState == "22012")
    {
        using var good = new NpgsqlCommand("SELECT 42");
        return (int)good.ExecuteScalar();
    }
    return -1;
$$ LANGUAGE plcsharp;

CREATE TEMP TABLE edits (id integer, label text);
CREATE FUNCTION smoke_stamp() RETURNS trigger AS $$
    tg.NewRow[0] = (int)tg.NewRow[0]! + 2;
    tg.NewRow[1] = (string)tg.NewRow[1]! + "世界";
    return ReturnMode.TriggerModify;
$$ LANGUAGE plcsharp;
CREATE TRIGGER stamp BEFORE INSERT ON edits FOR EACH ROW EXECUTE FUNCTION smoke_stamp();
INSERT INTO edits VALUES (40, 'hello');

DO $test$
DECLARE
    scalar_result integer := smoke_add(19, 23);
    squares integer[] := ARRAY(SELECT smoke_squares(3));
    spi_result integer := smoke_spi(2);
    tags text := smoke_reader();
    recovery integer := smoke_recovery();
BEGIN
    IF current_setting('server_version_num')::int / 10000 <> current_setting('smoke.major')::int OR
       smoke_versions() NOT LIKE format('.NET %s.%%, Npgsql %s.%%',
           current_setting('smoke.runtime'), current_setting('smoke.runtime')) THEN
        RAISE EXCEPTION 'unexpected runtime versions';
    END IF;
    IF scalar_result IS DISTINCT FROM 42 OR smoke_add(NULL, 1) IS NOT NULL THEN
        RAISE EXCEPTION 'scalar or null handling failed';
    END IF;
    RAISE NOTICE 'PASS scalar = %, NULL propagated', scalar_result;
    IF smoke_time('2050-01-01') IS DISTINCT FROM timestamp '2050-01-01 00:00:01' OR
       smoke_bits(B'1001110001000') IS DISTINCT FROM B'0110001110111' THEN
        RAISE EXCEPTION 'timestamp or bit string round trip failed';
    END IF;
    RAISE NOTICE 'PASS 64-bit timestamp and 13-bit varbit';
    IF squares IS DISTINCT FROM ARRAY[1,4,9] THEN
        RAISE EXCEPTION 'incorrect SRF output %', squares;
    END IF;
    RAISE NOTICE 'PASS SRF = %', squares;
    IF spi_result IS DISTINCT FROM 42 OR tags IS DISTINCT FROM 'café19café21' OR recovery IS DISTINCT FROM 42 THEN
        RAISE EXCEPTION 'SPI failed (%, %, %)', spi_result, tags, recovery;
    END IF;
    RAISE NOTICE 'PASS SPI = %, reader = %, recovered after SQLSTATE 22012', spi_result, tags;
    IF NOT EXISTS (SELECT FROM edits WHERE id = 42 AND label = 'hello世界') THEN
        RAISE EXCEPTION 'trigger did not rewrite row';
    END IF;
    RAISE NOTICE 'PASS trigger = (42, hello世界)';
END
$test$;
COMMIT;
