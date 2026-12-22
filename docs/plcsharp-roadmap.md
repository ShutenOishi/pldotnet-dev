# PL/C# roadmap

**PL/C#** is the working name for this independent C#-only development branch of Brick Abode's PL/.NET. The first evaluation target is PostgreSQL 19 on x64 Windows and Linux. [Build and verification](windows-support.md), the [deployment policy](deployment.md) and [EF Core over SPI](efcore-spi.md) describe the current implementation.

## Identity and compatibility

| Surface | Evaluation build | Owner decision before release |
| --- | --- | --- |
| Display name | PL/C# based on PL/.NET | Confirm name, visual identity and attribution. The existing PL/.NET artwork identifies the original project. |
| Repository | `ShutenOishi/pldotnet-dev` | Keep it unchanged pending the owner's discussion with the original project. |
| PostgreSQL extension | `CREATE EXTENSION pldotnet`, catalog version `0.12` | Choose whether to retain `pldotnet` or introduce `plcsharp` as a separate extension. |
| SQL language | `LANGUAGE plcsharp`, untrusted | Retain the language name so stored definitions stay valid. |
| PGXN distribution | Unpublished | Candidates include `plcsharp`, `pldotnet_csharp` and `plcsharp_spi`. Availability and ownership have not been checked. |
| Native module and assemblies | `$libdir/pldotnet`, `PlDotNET.*` | Keep stable until binary compatibility and migration plans are reviewed. |

Preserving the existing extension name is the simplest first migration. The `0.9--0.10` script changes the recorded version without changing the handler signatures. It covers the C#-only 0.9 catalog. The next script, `0.10--0.11`, adds the [warmup API](warmup.md). The `0.11--0.12` script adds explicit [schema and database warmup](warmup.md#warm-a-schema-or-database). A multi-language installation with F# dependencies needs a separate inventory and migration plan. Replacing files while a CLR is loaded is unsafe. Use a stopped server, a tested backup and a staging restore before upgrades.

If the owner chooses a separate extension, first design how it takes ownership of existing objects, their OIDs, dependencies, grants and dumps. Two packages cannot independently create the same globally named procedural language in one database. Do not drop a language with `CASCADE` to migrate users. Test restore and rollback with functions, triggers, dependent views, roles and old DLLs. Include the new per-runtime DLL allowlist in the migration.

## Attribution

Use the [NOTICE](../NOTICE) wording in source archives, binary packages and release notes.

> PL/C# (working name) is a C#-only derivative of PL/.NET by Brick Abode.
> Copyright (c) 2023 Brick Abode. The original PostgreSQL License is in LICENSE.
> The original file-level notices are retained in the source distribution.
> This independent development build does not imply endorsement by Brick Abode.

Retain the full [PostgreSQL License](../LICENSE), author credits and file-level notices. The inherited `src/pldotnet_spi.c` and `.h` headers reference Apache 2.0. Review these and other third-party notices before shipping binaries. Do not relicense inherited files as part of branding.

## Release gates

1. **Choose the supported deployment.** Confirm PG19 x64, the servicing window for each .NET major and the release policy for dependency and PostgreSQL patch updates. Decide whether to ship both images in one ZIP. Measure startup, working set and disk cost on representative servers before making the [ReadyToRun choice](measurements.md) permanent.
2. **Approve the trust model.** Require administrator-reviewed code and explicit execution grants. Review service accounts, ACLs, DLL search paths, logging, cancellation, memory limits and native failure paths. Hostile or multi-tenant code requires process isolation. The in-process engine has the full privileges of the server account.
3. **Qualify upgrades and packaging.** Test actual old installations, backups and restore, service restarts, Windows paths and installation under restricted service accounts. Inventory dependencies, produce an SBOM and third-party notices, sign archives and publish reproducible checksums. Regenerate distribution metadata and replace historical Docker and Debian recipes before advertising them.
4. **Extend coverage.** Keep the four PG19 CI jobs and SQL regression floor. Add multi-hour mixed EF and SPI workloads with repeated DDL, cancellation, early iterator termination, concurrent sessions and failure injection. Set resource budgets from measurements. Qualify more EF mappings and provider versions individually. Track CLR and EF cache retention when code is replaced.
5. **Prepare public documentation.** Resolve names, support channels, release versioning, vulnerability reporting and the boundary between PL/.NET and this derivative. Keep the old installation materials clearly marked as historical. Publish only after the owner approves the distribution identity and security policy.
