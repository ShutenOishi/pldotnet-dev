\echo Use "ALTER EXTENSION pldotnet UPDATE TO '0.10'" to load this file. \quit

-- The C entry points and untrusted language registration are unchanged.
-- Install the matching native module and both managed directories before
-- updating the catalog. Restart backends to retire the previous CLR.
