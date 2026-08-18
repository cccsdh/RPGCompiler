RPGCompiler
===========

Overview
--------
RPGCompiler is a small toolchain that parses a compact RPG-like DSL, generates C# source from that DSL, compiles the generated code at runtime with Roslyn, and executes it. The solution targets .NET 10 and is organized into three primary projects:

- src/RPGCompiler.Core: core parser, intermediate representation (IR), code generator and runtime helpers (DB, API, config)
- src/RPGCompiler.Console: a console driver that reads RPG source, emits C#, compiles it and invokes ProgramGenerated.RunAsync()
- src/RPGCompiler.TestHarness: a lightweight harness for exercising parsing, codegen and runtime helpers without external test frameworks

Key features
------------
- Parser and generator that emit async C# entrypoints suitable for runtime execution
- Provider-agnostic DB helpers with support for SQL Server, MySQL, PostgreSQL and SQLite
- Runtime SQL placeholder normalization so generated SQL can be written using :param style and bound correctly for the configured provider
- In-memory DB fallback and an SQLite-backed in-memory mode for more realistic local testing
- Configuration via appsettings.json with environment variable overrides used at runtime

Quick start
-----------
Requirements: .NET 10 SDK

Run the test harness:

    dotnet run --project src/RPGCompiler.TestHarness

Compile and run an RPG file via the console tool:

    dotnet run --project src/RPGCompiler.Console -- <path-to-file.rpg>

Configuration
-------------
The repository root appsettings.json controls connection strings and DB provider selection. At runtime the console copies selected values to environment variables consumed by generated code:

- RPGCOMPILER_DB — the connection string (or special values like InMemory)
- RPGCOMPILER_DB_PROVIDER — provider name (SqlServer, MySql, Postgres, Sqlite, InMemory)
- RPGCOMPILER_DB_MODE — provider mode (e.g., Sqlite:InMemory)
- RPGCOMPILER_API_BASE — base URL used by API helpers

Provider selection precedence:
1. RPGCOMPILER_DB_PROVIDER env var
2. appsettings.json: Db:Provider
3. Legacy / alternate keys in appsettings
4. Default: SqlServer

Notes about SQL and parameter styles
-----------------------------------
The generator emits SQL using :param placeholders (for clarity in the DSL). At runtime DbHelpers normalizes that SQL to the appropriate placeholder style for the configured provider (e.g., @param for SqlClient/Npgsql, ? for MySql if requested) and binds parameters in the correct order.

Roadmap
-------
Planned improvements and the envisioned direction of the project:

- Testing & CI
  - Add focused unit and integration tests for parser, generator and runtime helpers
  - Add GitHub Actions to validate builds and run the TestHarness on PRs

- DB provider abstraction
  - Harden the DbHelpers abstraction with better connection lifecycle and pooling guidance
  - Expand DBMAP/DBX mapping semantics to support multi-row mapping, transactions and richer type conversion

- API and external integrations
  - Add typed API mapping with pluggable authentication and retry/backoff helpers
  - Provide adapters to call external services and map responses into generated record types

- Developer tooling & packaging
  - Publish runtime helpers and generator as NuGet packages
  - Provide reusable templates and sample projects

- Editor and IDE integration (VS Code extension planned)
  - Phase 1: Provide a VS Code extension with file association, basic syntax highlighting and a "Compile RPG" command that invokes the console project to generate/compile/run the current file
  - Phase 2: Add tasks and launch configurations for debugging generated programs from VS Code
  - Phase 3: Implement a Language Server (LSP) for diagnostics, completions and go-to-definition for mappings and opcodes


VS Code extension concept
------------------------
The planned VS Code extension will start simple and iterate:

- Basic features (initial release)
  - .rpg file language association and syntax highlighting
  - A command palette command ("RPG: Compile and Run Current File") that executes the console tool (dotnet run --project src/RPGCompiler.Console -- ${file})
  - An output panel that shows generated C# source and runtime output

- Advanced features (later)
  - An LSP-based server to provide inline diagnostics, symbol navigation, and autocompletion
  - Tasks/launch integration to build and debug generated assemblies
  - Quick fixes that adjust generated SQL parameter styles or suggest mapping corrections

RPG command support
-------------------
This project implements a compact RPG-like DSL used by the parser and generator. Current coverage (implemented and exercised by the TestHarness and generator):

- DCL: declarations for inputs, outputs and mappings
- READ / READMAP: record reading and mapped field extraction
- DBQ / DBMAP: database query with mapping of columns to variables
- DBX: database execute/update statements
- APICALL / APIMAP: simple HTTP API calls with mapping of JSON responses to records
- CALL: invoke a generated or runtime helper (partial support)

Planned or partially implemented commands (work in progress):

- Multi-row DBMAP mapping, transactions and richer DBX semantics
- Full file-based I/O opcodes (WRITE, REWRITE, DELETE, CHAIN)
- Indicators, advanced control-level constructs and full RPG IV opcode parity
- Subprocedure signatures, parameter passing and scope rules matching RPG runtime behavior

If you rely on a specific RPG opcode that is not listed as implemented above, open an issue or submit a PR — the project is actively expanding command coverage.

License
-------
This project is licensed under the MIT License. See the LICENSE file for details.

