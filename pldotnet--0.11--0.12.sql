\echo Use "ALTER EXTENSION pldotnet UPDATE TO '0.12'" to load this file. \quit

-- Use the same per-target privilege checks, error isolation and 64-entry
-- limit as explicit warmup lists. Do not invoke the selected functions.
CREATE FUNCTION plcsharp_warmup_all(target_schema regnamespace DEFAULT NULL)
  RETURNS integer
  LANGUAGE SQL VOLATILE PARALLEL UNSAFE SECURITY INVOKER
  SET search_path = pg_catalog
BEGIN ATOMIC
  WITH eligible AS (
    SELECT p.oid, (row_number() OVER (ORDER BY p.oid) - 1) / 64 AS batch
    FROM pg_catalog.pg_proc AS p
    JOIN pg_catalog.pg_language AS l ON l.oid = p.prolang
    JOIN pg_catalog.pg_roles AS r ON r.oid = p.proowner
    WHERE l.lanname = 'plcsharp' AND p.prokind = 'f' AND r.rolsuper
      AND (target_schema IS NULL OR p.pronamespace = target_schema)
      AND has_schema_privilege(p.pronamespace, 'USAGE')
      AND has_function_privilege(p.oid, 'EXECUTE')
  ), chunks AS (
    SELECT array_agg(oid::regprocedure ORDER BY oid) AS targets
    FROM eligible GROUP BY batch ORDER BY batch
  )
  SELECT coalesce(sum(pldotnet.plcsharp_warmup(targets)), 0)::integer FROM chunks;
END;
REVOKE ALL ON FUNCTION plcsharp_warmup_all(regnamespace) FROM PUBLIC;
