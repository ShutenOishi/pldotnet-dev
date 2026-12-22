\echo Use "CREATE EXTENSION pldotnet" to load this file. \quit

-- .NET C# language
CREATE FUNCTION plcsharp_call_handler()
  RETURNS language_handler AS 'MODULE_PATHNAME'
  LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION plcsharp_inline_handler(internal)
  RETURNS VOID AS 'MODULE_PATHNAME'
  LANGUAGE C IMMUTABLE STRICT;

CREATE FUNCTION plcsharp_validator(oid)
  RETURNS VOID AS 'MODULE_PATHNAME'
  LANGUAGE C IMMUTABLE STRICT;

CREATE LANGUAGE plcsharp
  HANDLER plcsharp_call_handler
  INLINE plcsharp_inline_handler
  VALIDATOR plcsharp_validator;

-- Only explicitly authorized pool hooks should be able to request compilation.
CREATE FUNCTION plcsharp_warmup(targets regprocedure[] DEFAULT '{}')
  RETURNS integer AS 'MODULE_PATHNAME'
  LANGUAGE C VOLATILE PARALLEL UNSAFE;
REVOKE ALL ON FUNCTION plcsharp_warmup(regprocedure[]) FROM PUBLIC;
