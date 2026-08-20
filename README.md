RPGCompiler
===========

Overview
--------
RPGCompiler is a small toolchain that parses a compact RPG-like DSL, generates C# source from that DSL, compiles the generated code at runtime with Roslyn, and executes it. The solution targets .NET 10 and is organized into three primary projects, plus a standalone VS Code extension:

- src/RPGCompiler.Core: core parser, intermediate representation (IR), code generator and runtime helpers (DB, API, indicators, files, arrays, config)
- src/RPGCompiler.Console: a console driver that reads RPG source, emits C#, compiles it and invokes ProgramGenerated.RunAsync()
- src/RPGCompiler.TestHarness: a lightweight harness for exercising parsing, codegen and runtime helpers without external test frameworks
- vscode-extension: a separate npm/TypeScript project (not part of `RPGCompiler.sln`) providing `.rpg` syntax highlighting and a "Compile and Run" command - see "VS Code extension" below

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

- Editor and IDE integration (VS Code extension - see `vscode-extension/`)
  - Phase 1: [x] `.rpg` file association, TextMate syntax highlighting covering both the free-form DSL keywords and the classical fixed-format opcodes, and a "RPG: Compile and Run Current File" command that invokes the console project to generate/compile/run the active file, streaming output into an "RPGCompiler" output channel
  - Phase 2: [ ] Add tasks and launch configurations for debugging generated programs from VS Code
  - Phase 3: [ ] Implement a Language Server (LSP) for diagnostics, completions and go-to-definition for mappings and opcodes

- Classic RPG operation-code parity (gap analysis against the Unisys ClearPath MCP RPG Programming Reference Manual, form 8600 0544-103) - prioritized, numbered task list; full per-opcode status is tracked in "RPG command support" below
  - Priority 0 - fix existing bugs before adding scope (unblocks correct behavior of already-"working" features)
    1. [x] BEGSR/ENDSR: emit real subroutine codegen (async local functions) instead of being silently dropped by the generator
    2. [x] Z-ADD: correct semantics to zero-then-add instead of aliasing ADD's add-in-place codegen
    3. [x] SETOF/SETON: recognize the official SETOF mnemonic (parser previously only matched the non-standard "SETOFF") and give both real codegen backed by an indicator dictionary
    4. [x] MULT: recognize and generate the official mnemonic explicitly instead of relying on accidental prefix overlap with the non-standard alias "MUL"
    5. [x] READP: read backwards via a distinct `ReadPrevious` helper instead of silently aliasing to READ's forward-read codegen (this helper now lives on `FileHelpers` - see task 18)
  - Priority 1 - indicators and classical control flow (foundation for most remaining ops)
    6. [x] Promoted the ad hoc indicator dictionary from task 3 into a `Dictionary<string,bool>` with `Get`/`Set` extension helpers (`Indicators.cs`), plus a generic `*IN01` / `*IN(01)` / `*INLR` reference syntax usable in any EVAL-/IF-/DO- expression, and a generic `IND(ind1,ind2,ind3)` resulting-indicator suffix any classical opcode can parse (wired up for COMP in task 10; a "-" or blank slot means "not specified")
    7. [x] TAG/GOTO label-based branching (`TAG label`, `GOTO label`) - generates plain C# `goto`/label statements; inherits C#'s restriction against jumping into a nested block's scope
    8. [x] Fixed-format IFxx/DOUxx/DOWxx/ANDxx/ORxx condition-code (EQ/NE/LT/LE/GT/GE) suffix support (e.g. `IFEQ a b`, `DOWLT i 3`, `DOUGE j 3`, `ANDEQ`/`OREQ` chained onto a pending IFxx/DOUxx/DOWxx), alongside the existing free-form IF-/DO-; a bare `END` now also closes whichever of IF/DO is innermost
    9. [x] CASE/CAS/CASxx subroutine dispatch: `CASEQ a b sub` / `CASNE ...` chain into an if/else-if group closed by `END`, with a trailing unconditional `CAS sub` as the else branch; a standalone `CAS sub` (no group open) behaves like EXSR; `CASE selector` opens a group of `value: sub`, `v1 OR v2: sub`, `v1 THRU v2: sub`, and `*ELSE: sub` entries closed by `END`
    10. [x] COMP: `COMP a b IND(hi,lo,eq)` sets each named indicator from `a>b`/`a<b`/`a==b` (built on task 6's indicator infrastructure)
  - Priority 2 - arithmetic and data-movement completeness
    11. [x] MVR: DIV now captures Factor 1's pre-division value in a temp so an immediately-following `MVR result` gets the true remainder, even when Result aliases Factor 1
    12. [x] SQRT: `SQRT source result` via `Math.Sqrt`, cast to Result's declared type when known
    13. [x] Z-SUB: `Z-SUB source result` (negation, the Z-SUB analogue of Z-ADD)
    14. [x] TESTN/TESTZ codegen: `TESTN field IND(hi,lo,eq)` tests all-numeric/numeric-with-leading-blanks/all-blank (`TextTests.cs`); `TESTZ field IND(plus,minus,zero)` tests numeric sign - a simplified stand-in for the classical raw zone/sign-nibble test, since no byte-level field model exists (see task 17's note)
    15. [x] MOVE, MOVEL, MOVEA: `MOVE`/`MOVEL` both do a straightforward typed assignment/conversion into Result (exact left/right-justification and length padding aren't modeled - see task 17's note); `MOVEA source dest [destStartIndex]` copies array elements via `ArrayHelpers.MoveArray`
    16. [x] Array/vector model: `DCL- name TYPE(len) DIM(n)` declares a native C# array (e.g. `int[]`); elements are accessed with ordinary 0-based C# indexing (`name[i]`) in EVAL-/IF- expressions
    17. [x] XFOOT (`XFOOT array result`, via `Enumerable.Sum`) and MOVEA (above) are implemented on top of task 16's array model. MHHZO/MHLZO/MLHZO/MLLZO, BITON/BITOF, and TESTB (finish) remain **deferred** - they operate on raw zone/sign nibbles and individual bits of a field's byte representation, which has no equivalent in this codebase's typed-variable model (fields are plain `int`/`string`/`decimal`, not byte buffers). Implementing them faithfully would need a new byte-level field storage layer; approximating them loosely was judged more misleading than leaving them unimplemented
  - Priority 3 - file I/O parity
    18. [x] File model: `DCLF- fileName KEY(keyField)` declares an in-memory, optionally-keyed "file" (`FileHelpers.cs` / `RpgFile`); since this compiler has no external file-system or program-cycle input, records are seeded at runtime via `FileHelpers.Seed(name, records)` (callable directly from EVAL- since it passes through raw C#). CHAIN, READ/READP, READE, SETLL, DELET, and CLOSE all now operate against this model instead of the old `RecordHelpers` stub (removed)
    19. [x] Resulting indicators for not-found/EOF/error: CHAIN/READE report found/matched, READ/READP report EOF, DELET reports failure - all via the `IND(...)` suffix from task 6, e.g. `CHAIN file key IND(90)`, `READ file IND(99)`
    20. [x] DSPLY for interactive console I/O: `DSPLY message` writes to the console; `DSPLY message result` also prompts via `Console.ReadLine()` into Result. A quote-aware tokenizer (`TokenizeRespectingQuotes`) lets the message argument be a literal with embedded spaces (e.g. `DSPLY "Enter your name:" name`)
    21. [x] EXCPT for exception output groups: `EXCPT file field1=expr1,field2=expr2` builds a record from the given field=expr pairs and appends it to the in-memory file via a new `FileHelpers.Append`; as a bonus, WRITE (previously a dead stub) now uses the same mechanism (`WRITE file field1=expr1,...`) since there was no reason to leave it unwired once `Append` existed
  - Priority 4 - subroutines and external calls
    22. [x] EXSR: recognized as an alias that reuses CALL's existing statement type/codegen - it already awaits when the target is a BEGSR-defined subroutine and calls synchronously otherwise
    23. [x] EEXSR/PARAM: `EEXSR name [resultVar]` followed by zero or more `PARAM value` lines (accumulated like ANDxx/ORxx) compiles to `[resultVar =] [await ]name(value1, value2, ...)`; targets an external method by name (a local BEGSR subroutine has no parameters to receive them)
  - Priority 5 - utility opcodes
    24. [x] TIME: `TIME result` assigns `DateTime.Now` (or an `HHmmss` int/decimal/string) based on Result's declared type
    25. [x] DUMP, DEBUG: `DEBUG "label" item` prints a labelled diagnostic line; `DUMP` prints a fixed marker rather than enumerating all variables, since C# can't reflect over local variables and BEGSR subroutines are separate closures with their own scopes (a full "everything in scope" dump isn't reliably expressible from generated top-level code)
    26. [x] LOKUP, SORTA: `LOKUP value array [resultIndexVar] IND(found)` is an exact-match search only (no nearest-higher/lower, which the classical opcode derives from an already-sorted array); `SORTA array [DESC]` sorts in place via `Array.Sort`/`Array.Reverse`
    27. [x] DEFN: `DEFN sourceField newField` declares a new variable whose C# type is copied from an already-declared source field (length +/- adjustment isn't modeled, consistent with task 15's MOVE/MOVEL simplification)
  - Priority 6 - deferred byte-level field model (split out of task 17): a proper storage layer for MHHZO/MHLZO/MLHZO/MLLZO, BITON/BITOF, and a fully faithful TESTB/TESTZ, if a real need for byte-level field manipulation emerges
  - Out of scope: RECV/SEND (Unisys COMS remote-file messaging), ZIP (WFL job-control integration), and FORCE (overrides the RPG program cycle's next input source - this compiler has no program-cycle model at all, everything is explicit/imperative) are either ClearPath MCP OS-specific or incompatible with this compiler's execution model

VS Code extension
-----------------
Lives in `vscode-extension/` (a standalone npm/TypeScript project, not part of `RPGCompiler.sln`).

- Basic features (implemented)
  - `.rpg` file language association and TextMate syntax highlighting
  - A command palette / editor-context command ("RPG: Compile and Run Current File") that runs
    `dotnet run --project <rpgcompiler.consoleProjectPath> -- <activeFile>` from the workspace
    root (saving the file first if dirty) and streams stdout/stderr into an "RPGCompiler" output
    channel
  - `rpgcompiler.dotnetPath` and `rpgcompiler.consoleProjectPath` settings so the extension works
    whether or not it's opened inside this repository

- Advanced features (later)
  - Tasks/launch configurations to build and debug the generated assembly, rather than only
    running it end-to-end
  - An LSP-based server to provide inline diagnostics, symbol navigation, and autocompletion
  - Quick fixes that adjust generated SQL parameter styles or suggest mapping corrections

See `vscode-extension/README.md` for how to build and run it (`npm install && npm run compile`,
then F5 to launch an Extension Development Host).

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
- REWRITE against the in-memory file model (CHAIN/READ/READE/SETLL/DELET/CLOSE/WRITE/EXCPT are implemented - see the opcode table below)
- Full RPG IV opcode parity (byte-level zone/bit field manipulation is deferred - see the Roadmap)
- Subprocedure signatures, parameter passing and scope rules matching RPG runtime behavior

If you rely on a specific RPG opcode that is not listed as implemented above, open an issue or submit a PR — the project is actively expanding command coverage.

### Classic RPG operation code status

The table below tracks every operation code documented in Section 16 ("Operation Codes") of the Unisys ClearPath MCP RPG Programming Reference Manual (form 8600 0544-103) against the current parser/generator (`src/RPGCompiler.Core/Parser.cs`, `Generator.cs`). This is the classic fixed-format RPG II/III opcode set the manual describes, which is broader than the compact free-form DSL implemented above. See the Roadmap section for the phased plan to close these gaps.

Status legend: **Implemented** — has working codegen (a "(simplified)" suffix means a deliberately scoped-down approximation, noted in that row); **Partial** — recognized by the parser but generates only a comment stub, or the codegen is naive/incomplete/incorrect; **Not implemented** — no parsing or codegen at all; **Deferred** — intentionally not attempted because it needs foundational work not yet justified (see Roadmap Priority 6); **Out of scope** — incompatible with this compiler's architecture or ClearPath MCP OS-specific, not applicable to a portable .NET target.

| Opcode | Category | What it does | Status | Notes |
|---|---|---|---|---|
| ADD | Arithmetic | Add Factor 2 to Factor 1, store sum in Result | Partial | Naive 2/3-operand form only; no half-adjust or resulting indicators |
| SUB | Arithmetic | Subtract Factor 2 from Factor 1 into Result | Partial | Same limitations as ADD |
| MULT | Arithmetic | Multiply Factor 1 by Factor 2 into Result | Implemented | Official mnemonic now recognized and generated directly, alongside the legacy "MUL" alias |
| DIV | Arithmetic | Divide Factor 1 by Factor 2 into Result | Partial | No remainder/MVR pairing, no divide-by-zero handling |
| MVR | Arithmetic | Move the remainder of the preceding DIV into Result | Implemented | DIV now captures Factor 1's original value so `MVR result` gets the true remainder even when Result aliases Factor 1 |
| SQRT | Arithmetic | Square root of Factor 2 into Result | Implemented | `SQRT source result` via `Math.Sqrt`, cast to Result's declared type |
| XFOOT | Arithmetic | Sum all elements of a numeric array into Result | Implemented | `XFOOT array result` via `Enumerable.Sum`, built on the new `DIM(n)` array model |
| Z-ADD | Arithmetic | Zero Result, then add Factor 2 | Implemented | `Z-ADD source result` now generates a plain assignment instead of reusing ADD's add-in-place codegen |
| Z-SUB | Arithmetic | Zero Result, then subtract Factor 2 | Implemented | `Z-SUB source result` generates a negation |
| COMP | Comparison | Compare Factor 1 to Factor 2, set indicators | Implemented | `COMP a b IND(hi,lo,eq)` sets each named indicator |
| TESTN | Comparison | Test whether a field is all-numeric | Implemented | `TESTN field IND(hi,lo,eq)` tests all-numeric/leading-blanks/all-blank via `TextTests` |
| TESTZ | Comparison | Test the zone/sign of a field | Implemented (simplified) | `TESTZ field IND(plus,minus,zero)` tests the field's numeric sign rather than its raw storage zone/sign nibble - no byte-level field model exists |
| MOVE | Move | Move Factor 2 into Result, right-justified | Implemented (simplified) | `MOVE source result` does a typed assignment/conversion; exact right-justification and length padding aren't modeled |
| MOVEL | Move | Move Factor 2 into Result, left-justified | Implemented (simplified) | Same codegen as MOVE (see above); left-justification/padding aren't modeled |
| MOVEA | Move | Copy contiguous array elements | Implemented | `MOVEA source dest [destStartIndex]` via `ArrayHelpers.MoveArray`, built on the new `DIM(n)` array model |
| MHHZO / MHLZO / MLHZO / MLLZO | Move zone | Move zone/sign nibbles between fields | Deferred | Operates on raw storage nibbles; needs a byte-level field model this codebase doesn't have (fields are plain int/string/decimal) - see Roadmap Priority 6 |
| BITOF / BITON | Binary field | Turn bits off/on in a 1-byte field | Deferred | Same byte-level field model gap as the zone-move opcodes above |
| TESTB | Binary field | Test bits in a 1-byte field | Partial | Parsed, no codegen; same byte-level field model gap |
| SETOF | Indicator | Turn off named indicators | Implemented | Official SETOF mnemonic now recognized (legacy "SETOFF" still accepted); writes to a runtime indicator dictionary |
| SETON | Indicator | Turn on named indicators | Implemented | Writes to the same runtime indicator dictionary as SETOF, readable elsewhere via `*IN01`/`*IN(01)`/`*INxx` in any EVAL-/IF-/DO- expression |
| GOTO | Branching | Branch to a TAG label | Implemented | Generates a plain C# `goto`; subject to C#'s rule against jumping into a nested block's scope |
| TAG | Branching | Mark a GOTO branch target | Implemented | Generates a C# label |
| ANDxx / ORxx | Structured | Chain conditions onto IFxx/DOUxx/DOWxx | Implemented | Extends a pending IFxx/DOUxx/DOWxx's condition left-to-right (e.g. `IFEQ a b` + `ANDNE c d`) |
| CAS / CASxx / CASE | Structured | Conditional/multi-way subroutine dispatch | Implemented | CASxx/CAS compile to an if/else-if/else chain of subroutine calls; CASE supports value, `OR`, `THRU`, and `*ELSE` entries |
| DO | Structured loop | Fixed-count loop | Implemented | Free-form `DO-` count/while and classical DOUxx/DOWxx are all supported |
| DOUxx / DOWxx | Structured loop | Do-until / do-while with condition codes | Implemented | `DOWxx` compiles to a pre-test `while`; `DOUxx` compiles to a post-test `do/while` |
| IFxx / IFxx-ELSE | Structured | Conditional with condition codes | Implemented | Free-form `IF-`/`ELSEIF-`/`ELSE`/`ENDIF` and classical `IFxx` (with `ANDxx`/`ORxx` chaining) both supported |
| BEGSR / ENDSR | Subroutine | Mark subroutine start/end | Implemented | Generates an `async Task` local function per subroutine; CALL invokes it with `await` |
| EXSR | Subroutine | Call a subroutine | Implemented | Recognized as an alias reusing CALL's statement type/codegen; awaits when the target is a BEGSR-defined subroutine |
| EEXSR / PARAM | Subroutine/Library | Call an external subroutine with ordered parameters | Implemented | `EEXSR name [resultVar]` plus positional `PARAM value` lines compiles to `[resultVar =] name(value1, value2, ...)`; targets an external method, since a local BEGSR subroutine takes no parameters |
| CHAIN | I/O | Random-access read by key | Implemented | `CHAIN file key IND(found)` looks up the key in an in-memory keyed `FileHelpers`/`RpgFile` table; field-level result mapping is still a gap |
| CLOSE | I/O | Close a file | Implemented | `CLOSE file` marks the in-memory file closed |
| DELET | I/O | Delete a record | Implemented | `DELET file IND(failed)` removes the current record from the in-memory file |
| DSPLY | I/O | Display data / prompt an operator | Implemented | `DSPLY message` writes to the console; `DSPLY message result` also reads a line into Result |
| EXCPT | I/O | Write exception output records | Implemented | `EXCPT file field1=expr1,field2=expr2` builds and appends a record via `FileHelpers.Append` (WRITE now uses the same mechanism) |
| FORCE | I/O | Override which file feeds the next program cycle | Out of scope | This compiler has no RPG program-cycle model at all (execution is explicit/imperative), so FORCE has no meaningful target |
| READ | I/O | Read the next record sequentially | Implemented | `READ-`/`READMAP-` supported; now backed by the in-memory keyed file model with a real EOF resulting indicator via `IND(eof)` |
| READE | I/O | Read next record while key matches | Implemented | `READE file key IND(noMatch)`; the record is left unconsumed if the key doesn't match |
| READP | I/O | Read the previous record | Implemented | Generates a call to a distinct `ReadPrevious` helper (now on `FileHelpers`) instead of aliasing READ's codegen |
| RECV / SEND | I/O | Remote/COMS file messaging | Out of scope | ClearPath MCP-specific remote communications |
| SETLL | I/O | Set the lower key limit for sequential reads | Implemented | `SETLL file key` positions the in-memory file's cursor via `FileHelpers.SetLowerLimit` |
| DEBUG | Other | Emit indicator/field diagnostics | Implemented (simplified) | `DEBUG "label" item` prints a labelled diagnostic line to the console |
| DEFN | Other | Define a new field from an existing one | Implemented (simplified) | `DEFN sourceField newField` copies the source field's C# type; length +/- adjustment isn't modeled |
| DUMP | Other | Produce a symbolic program-state dump | Implemented (simplified) | Prints a fixed marker rather than enumerating all variables - C# can't reflect over local variables, and BEGSR subroutines are separate closures with their own scopes |
| LOKUP | Other | Search a vector/array | Implemented (simplified) | `LOKUP value array [resultIndexVar] IND(found)` is an exact-match search only - no nearest-higher/lower |
| SORTA | Other | Sort an array in place | Implemented | `SORTA array [DESC]` via `Array.Sort`/`Array.Reverse` |
| TIME | Other | Retrieve current system time/date | Implemented | `TIME result` assigns `DateTime.Now` or an `HHmmss` int/decimal/string based on Result's declared type |
| ZIP | Other | Activate a WFL statement | Out of scope | ClearPath MCP job-control (WFL) integration |

License
-------
This project is licensed under the MIT License. See the LICENSE file for details.

