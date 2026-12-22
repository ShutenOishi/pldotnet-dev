\echo Use "ALTER EXTENSION pldotnet UPDATE TO '0.11'" to load this file. \quit

-- Only explicitly authorized pool hooks should be able to request compilation.
CREATE FUNCTION plcsharp_warmup(targets regprocedure[] DEFAULT '{}')
  RETURNS integer AS 'MODULE_PATHNAME'
  LANGUAGE C VOLATILE PARALLEL UNSAFE;
REVOKE ALL ON FUNCTION plcsharp_warmup(regprocedure[]) FROM PUBLIC;
