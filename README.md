RPGCompiler
===========

Overview
--------
RPGCompiler compiles RPG source to C#, compiles the generated code at runtime with Roslyn, and executes it. It has two front ends, chosen automatically from the source layout (or with `--format`):

- **Fixed-format RPG** - column-oriented RPG II specifications as described by the Unisys ClearPath MCP RPG Programming Reference Manual (form 8600 0544-103, in the repository root), with RPG's own data semantics and program logic cycle. See "Fixed-format RPG support" below; the goal is to get as close to full RPG language support as possible, tracked in the Roadmap.
- **Free-form DSL** - a compact RPG-inspired line-based language (`DCL-`, `EVAL-`, `IF-`, `DBQ-`, `APICALL-`, ...) with database and HTTP API helpers. See "Free-form DSL" below.

The solution targets .NET 10 and is organized into four primary projects, plus a standalone VS Code extension:

- src/RPGCompiler.Core: both front ends and their runtimes - the DSL parser/generator and helpers (DB, API, indicators, files, arrays, config), and under `Classic/` the fixed-format parser, generator and RPG runtime (`RpgProgram`, exact decimal arithmetic, EBCDIC data model, indicators, vectors)
- src/RPGCompiler.Console: a console driver that reads RPG source, emits C#, compiles it and invokes ProgramGenerated.RunAsync()
- src/RPGCompiler.LanguageServer: a Language Server Protocol server (diagnostics, completions, go-to-definition, hovers) used by the VS Code extension
- src/RPGCompiler.TestHarness: a lightweight harness for exercising parsing, codegen and runtime helpers without external test frameworks
- vscode-extension: a separate npm/TypeScript project (not part of `RPGCompiler.sln`) providing `.rpg` syntax highlighting and a "Compile and Run" command - see "VS Code extension" below

Key features
------------
- Fixed-format RPG II with RPG's semantics: exact 23-digit decimal arithmetic with truncation and half adjust, an EBCDIC zoned/sign/bit data model, conditioning and resulting indicators, arrays and tables with compile-time data, structured operations, subroutines and the program logic cycle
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

For example, the fixed-format sample `src/RPGCompiler.Console/commission.rpg` (compile-time tables, LOKUP, half-adjusted arithmetic, CASE, a subroutine and LR total calculations) or the DSL sample `src/RPGCompiler.Console/sample.rpg`.

Console options (after the file path):

- `--debug` - write the generated C# to `<rpg-file-dir>/.rpgcompiler/<name>.g.cs` (plus a `.dll`/`.pdb`) and compile it unoptimized with full debug info, so a .NET debugger can set breakpoints in and step through the generated program
- `--emit-dir <dir>` - write the `--debug` output to `<dir>` instead (implies `--debug`)
- `--break` - break at the start of the generated `RunAsync()` when a debugger is attached (implies `--debug`)
- `--no-run` - compile only; the exit code is 1 if compilation fails (compile failures now return 1 in every mode)
- `--format fixed|dsl` - override the front end detected from the source layout (fixed format has blanks or a sequence number in columns 1-5 and a form type in column 6)

Fixed-format compile errors are printed as `file(line,col,line,col): error RPG: message`, the same shape as C# diagnostics, so they appear in VS Code's Problems panel via the `check` task. An RPG run-time error (e.g. DIVIDE BY ZERO) ends the program with exit code 4.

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

- Editor and IDE integration (VS Code extension - see "VS Code extension" below)
  - Map breakpoints and stepping to `.rpg` source lines instead of the generated C# (both generators can already emit `#line` mappings, used by the language server)
  - Fixed-format editing aids: column rulers, overtype-friendly completion, and snippets for each specification form
  - Language server follow-ups: find references/rename, a document outline, and quick fixes

- Fixed-format RPG language support - the path to full coverage of the ClearPath MCP RPG manual, in priority order (what is already supported is listed under "Fixed-format RPG support" below)
  1. Files and input: File Description (F) Specifications and disk files (sequential, indexed and direct organization over fixed-length record files); Input (I) Specifications with record identification codes, record-identifying, field, control-level and matching-record indicators, zoned/packed/binary field formats, data structures and the local data area; the rest of the program logic cycle (primary/secondary file reads, end of file, record selection, control breaks for L1-L9, matching records and MR, look-ahead fields); the I/O operations CHAIN, READ, READE, READP, SETLL, DELET, CLOSE and FORCE; preexecution-time vectors and record-address files
  2. Output: Output-Format (O) Specifications (heading/detail/total/exception records, output indicators, spacing and skipping, end positions, constants, edit codes and edit words, *PLACE, Blank After, PAGE/PAGEn numbering, overflow indicators and fetch overflow); printer files; EXCPT with exception output groups; record addition, deletion and update; writing vectors at end of job; Line Counter Specifications; DSPLY/DEBUG/DUMP output to the files they name
  3. Library Specifications with EEXSR/PARAM, calling library subroutines as .NET methods
  4. Remaining specification features: Alternate Collating Sequence and File Translation Specifications; the Control Specification entries not yet honored (columns 10, 17, 22, 24, 40-46, 52-53); packed, binary and separately signed vector formats; zero/blank indicators; external indicators U1-U8 from run-time settings; compiler control records ($INCLUDE and friends) and sequence checking; the run-time error messages of Appendix A
  - Out of scope: Telecommunications Specifications and MCS, COMS and DMSII operations (Volume 2 of the manual), RECV/SEND (COMS remote files), ZIP (WFL job control), Attribute Specifications (MCP file attributes), and the CENTRALSUPPORT internationalization procedures - all specific to ClearPath MCP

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

- Tasks and debugging (implemented)
  - "RPG: Debug Current File" (command palette / editor context menu), or F5 / an `rpg`
    launch configuration: builds `RPGCompiler.Console`, then debugs it with the C# extension's
    `coreclr` debugger on the `.rpg` file with `--debug`, so you can set breakpoints in and step
    through the generated `.rpgcompiler/<name>.g.cs`. Requires the C# extension
    (`ms-dotnettools.csharp`)
  - `rpg` tasks: `run` (compile and run in a terminal) and `check` (compile only, errors go to
    the Problems panel)

- Language server (implemented) - `src/RPGCompiler.LanguageServer`, a dependency-free LSP
  server over stdio that the extension builds and starts automatically
  - Fixed-format source: diagnostics on the exact columns of the field at fault (from the
    classic compiler, plus C# errors mapped back to lines), hovers that name the coding-form
    field under the cursor and what it means for that line's operation code, completions by
    column (operation codes in 28-32, fields/labels/subroutines in the factor and result
    columns, indicators in 9-17 and 54-59), and go-to-definition to where a field, vector,
    label or subroutine is defined
  - Free-form DSL:
    - Diagnostics as you type: unbalanced IF/DO/BEGSR blocks, unrecognized or unimplemented
      statements, opcodes whose operands generate no code, and C# compile errors in the
      generated program mapped back to the `.rpg` line that produced them (via `#line`)
    - Completions for statement keywords/opcodes (with syntax and descriptions), declared
      variables, files, subroutines, TAG labels, and `*INxx` indicators
    - Go-to-definition from any use of a variable, file, subroutine or label (including
      READMAP-/DBMAP-/APIMAP- mapping targets) to its DCL-/DEFN/DCLF-/BEGSR/TAG declaration
    - Hovers showing an opcode's syntax and description, or a symbol's declaration
- Syntax highlighting for both: fixed-format lines are colored by coding-form column (sequence,
  form type, control level, indicators, factors, operation, result, length/decimals, resulting
  indicators, comments), and compile-time vector data after `**` records

- Later: see "Editor and IDE integration" in the Roadmap above

See `vscode-extension/README.md` for how to build and run it (`npm install && npm run compile`,
then F5 to launch an Extension Development Host).

Fixed-format RPG support
------------------------
The classic front end (`src/RPGCompiler.Core/Classic/`) parses column-oriented RPG II source and generates a C# class deriving from `RpgProgram`, which supplies the program logic cycle and the operation codes' run-time semantics. The calculations become one flat method of labeled statements, so GOTO can branch anywhere RPG allows (backward, into or out of structured blocks, between detail and total calculations, out of subroutines), and EXSR returns through a return-address stack. The TestHarness checks the implementation against the manual's worked examples and tables (`src/RPGCompiler.TestHarness/ClassicTests.cs`).

Specifications
- Control (H): Debug (column 15), Inverted Print (21, for UDATE and TIME order), Date Format (23), Collating Sequence (26: EBCDIC or ASCII), Run-Time Error (49), Halt Indicator (50) and Source Input Dialect (51). Other columns are accepted but not yet honored.
- Extension (E): arrays and tables (names beginning with TAB, with hold area and hold pointer), including alternating vectors, sequence A/D, and compile-time data after `**` or `VVECTOR [SEQ]` records (short loads are filled with the defaults for the vector's sequence). Execution-time vectors are loaded by calculations. Preexecution-time vectors and To Filename output need File Description Specifications (Roadmap).
- Calculation (C): every column - control level (L0-L9, LR, SR, AN/OR continuation lines), up to three conditioning indicators per line with N, Factor 1, operation, Factor 2, Result Field defined on the fly by Field Length and Decimal Positions, Half Adjust and resulting indicators. Detail calculations, then total calculations, then subroutines, as the manual requires.
- File Description, Input, Output-Format, Line Counter, Library, Telecommunications and Attribute Specifications are recognized and reported as not yet supported (see the Roadmap).

Data
- Numeric fields hold up to 23 digits exactly (BigInteger-based decimal arithmetic), with decimal alignment, high- and low-order truncation to the Result Field's size, and half adjust (add 5 at the first dropped digit). Alphanumeric fields are fixed length (up to 9999), blank padded.
- Character data is viewed through EBCDIC (code page 037) wherever RPG's semantics depend on bytes: numeric data moves in unpacked form with the sign in the zone of the rightmost character (a negative 3 is `L`), zone and bit operations work on real nibbles and bits, and alphanumeric comparisons use the EBCDIC collating sequence (letters before digits) unless column 26 of the Control Specification is S.
- Literals: numeric (up to 10 characters), alphanumeric in apostrophes (up to 8, with `''` for an apostrophe), and hexadecimal `@C1C2@` (EBCDIC bytes). Figurative constants *BLANK(S) and *ZERO(S) take the other operand's type and length.
- Special words UDATE, JDATE, UMONTH, UDAY, UYEAR, UTIME and UDAYNM (captured at beginning of job), PAGE/PAGE1-PAGE9, and the indicator aliases *INxx (a 1-character field per indicator) and *IN (the 99-element array of indicators 01-99).

Program logic cycle
- Each cycle: detail output point, indicator initialization (L1-L9, halt and 1P off, L0 on), the LR test, total calculations (skipped on the first cycle), the end-of-job test and detail calculations. Turning on LR leads to an orderly end: L0-L9 and LR on, final total calculations, end of job.
- Halt indicators H0-H9 on after detail calculations end the program in an orderly manner (or continue, with G in column 50). Without files there is no record input, so - as in RPG - calculations repeat each cycle until LR is turned on.
- Run-time errors (DIVIDE BY ZERO, SQRT OPERATION ERROR, SUBSCRIPT ERROR, no matching CASE label) end the program, or are reported and skipped with G in column 49.

### Operation code status (fixed format)

| Opcode | Status | Notes |
|---|---|---|
| ADD, SUB, MULT, DIV | Implemented | Factor 1 defaults to the Result Field; half adjust; resulting indicators plus/minus/zero; whole-array operands element by element (a scalar applies to every element) |
| MVR | Implemented | Must immediately follow DIV; the remainder is Factor 1 minus the truncated quotient times Factor 2 |
| SQRT | Implemented | Rounded to the Result Field's decimal positions (Table 16-3); a negative value is a SQRT OPERATION ERROR |
| XFOOT, Z-ADD, Z-SUB | Implemented | |
| COMP | Implemented | Numeric by value after alignment; alphanumeric blank-padded in the collating sequence |
| TESTN, TESTZ, TESTB | Implemented | On the EBCDIC zone/digit nibbles and bits, per the manual's tables |
| MOVE, MOVEL | Implemented | Character-level moves with the manual's sign transfer rules between numeric and alphanumeric data (Tables 16-4 to 16-8); decimal points ignored |
| MOVEA | Implemented | Across element boundaries, numeric elements in right f-zone form, indexed start elements, *BLANK filling the rest of an array (Table 16-7) |
| MHHZO, MHLZO, MLHZO, MLLZO | Implemented | Zone moves including numeric sign positions |
| BITON, BITOF | Implemented | Bit numbers '0'-'7' (bit 0 leftmost) or a 1-byte field |
| SETON, SETOF | Implemented | 1P, MR and overflow indicators can't be set |
| GOTO, TAG | Implemented | Branches anywhere in the calculations; leaving a subroutine abandons the call; ENDSR can carry a label |
| IFxx, ELSE, ANDxx, ORxx | Implemented | ANDxx/ORxx build the condition in AND-within-OR groups |
| DO, DOUxx, DOWxx, END | Implemented | DO start/limit/index and END increment; conditioning indicators on END decide whether a loop repeats |
| CASxx, CAS | Implemented | Group closed by END; resulting indicators set by each comparison; not allowed inside subroutines |
| CASE | Implemented | Labels `value :`, `v THRU v :`, `v OR v :`, `*ELSE :`; no match without *ELSE is a run-time error |
| BEGSR, ENDSR, EXSR | Implemented | Nested EXSR; subroutines follow all detail and total calculations |
| DEFN | Implemented | *LIKE DEFN with +n/-n length adjustment |
| LOKUP | Implemented | One- and two-vector searches for equal, nearest higher or nearest lower (ordered vectors), from an indexed start element; table hold pointers and index fields set as the manual describes |
| SORTA | Implemented | Into the array's declared sequence; alphanumeric elements in EBCDIC order |
| TIME | Implemented | 6-digit HHMMSS or 12-digit time and date |
| DSPLY | Implemented | Console display and operator input; the display file in Factor 2 isn't checked yet |
| DEBUG, DUMP | Implemented | DEBUG compiled only with 1 in column 15 of the Control Specification; both write to the console rather than the named file for now |
| EEXSR, PARAM | Not yet | Need Library Specifications (Roadmap phase 3); skipped with a warning |
| CHAIN, READ, READE, READP, SETLL, DELET, CLOSE, EXCPT, FORCE | Not yet | Need File Description, Input and Output Specifications (Roadmap phases 1-2); skipped with a warning |
| RECV, SEND, ZIP | Out of scope | ClearPath MCP-specific (COMS remote files, WFL) |

Free-form DSL
-------------
The DSL front end (`src/RPGCompiler.Core/Parser.cs`, `Generator.cs`) covers:

- DCL: declarations for inputs, outputs and mappings
- READ / READMAP: record reading and mapped field extraction
- DBQ / DBMAP: database query with mapping of columns to variables
- DBX: database execute/update statements
- APICALL / APIMAP: simple HTTP API calls with mapping of JSON responses to records
- CALL: invoke a generated or runtime helper (partial support)

Planned or partially implemented commands (work in progress):

- Multi-row DBMAP mapping, transactions and richer DBX semantics
- REWRITE against the in-memory file model (CHAIN/READ/READE/SETLL/DELET/CLOSE/WRITE/EXCPT are implemented - see the opcode table below)
- Subprocedure signatures, parameter passing and scope rules matching RPG runtime behavior

For RPG semantics (fixed-length fields, truncation and half adjust, zone and bit operations, the program cycle) use fixed-format source instead.

### DSL forms of the classic operation codes

How the DSL spells each Section 16 operation code (e.g. `ADD a b result`, `COMP a b IND(hi,lo,eq)`), and how faithfully. These are approximations on plain C# `int`/`string`/`decimal` variables; the fixed-format front end implements the real semantics (see "Fixed-format RPG support").

Status legend: **Implemented** — has working codegen (a "(simplified)" suffix means a deliberately scoped-down approximation, noted in that row); **Partial** — recognized by the parser but generates only a comment stub, or the codegen is naive/incomplete/incorrect; **Not in the DSL** — use fixed-format source; **Out of scope** — ClearPath MCP OS-specific.

| Opcode | Category | What it does | Status | Notes |
|---|---|---|---|---|
| ADD | Arithmetic | Add Factor 2 to Factor 1, store sum in Result | Partial | Naive 2/3-operand form only; no half-adjust or resulting indicators |
| SUB | Arithmetic | Subtract Factor 2 from Factor 1 into Result | Partial | Same limitations as ADD |
| MULT | Arithmetic | Multiply Factor 1 by Factor 2 into Result | Implemented | Official mnemonic now recognized and generated directly, alongside the legacy "MUL" alias |
| DIV | Arithmetic | Divide Factor 1 by Factor 2 into Result | Partial | Pairs with MVR (see below); no divide-by-zero handling |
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
| MHHZO / MHLZO / MLHZO / MLLZO | Move zone | Move zone/sign nibbles between fields | Not in the DSL | Operates on raw zone/sign nibbles, which the DSL's plain int/string/decimal variables don't have; supported in fixed-format source |
| BITOF / BITON | Binary field | Turn bits off/on in a 1-byte field | Not in the DSL | Same as the zone-move opcodes above; supported in fixed-format source |
| TESTB | Binary field | Test bits in a 1-byte field | Partial | Parsed, no codegen (no byte-level data in the DSL); supported in fixed-format source |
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
| FORCE | I/O | Override which file feeds the next program cycle | Not in the DSL | The DSL has no program cycle; in fixed-format source FORCE arrives with File Description and Input Specifications (Roadmap) |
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

