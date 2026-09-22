RPGCompiler VS Code Extension
==============================

Editor support for RPGCompiler's two source formats - fixed-format (column-oriented) RPG and
the free-form DSL: `.rpg` file association, syntax highlighting, a language server
(diagnostics, completions, go-to-definition, hovers), a "Compile and Run" command that invokes
the `RPGCompiler.Console` project on the active file, tasks, and debugging of the generated C#
program. The format is detected from the source layout.

Remaining editor work is tracked in the repository root README's Roadmap ("Editor and IDE
integration").

Features
--------
- `.rpg` files are recognized as the "RPG" language, with syntax highlighting for both the
  modern free-form DSL keywords (`DCL-`, `EVAL-`, `IF-`, `CALL-`, `DBQ-`, `APICALL-`, ...) and
  the classical fixed-format opcodes (`ADD`, `Z-ADD`, `IFEQ`, `CASxx`, `CHAIN`, `DSPLY`, ...).
- Command palette / editor context menu: **RPG: Compile and Run Current File**. Saves the
  active file if dirty, then runs
  `dotnet run --project <consoleProjectPath> -- <activeFile>`
  from the workspace root, streaming output into an "RPGCompiler" output channel.
- Command palette / editor context menu: **RPG: Debug Current File** (or F5 on an `.rpg` file
  with no `launch.json`). See "Debugging" below.
- `rpg` tasks (**Terminal > Run Task... > rpg**): `run current file` compiles and runs the
  active file in a terminal; `check current file` compiles it without running and reports
  compile errors in the Problems panel.

Fixed-format editing
--------------------
Fixed-format lines are highlighted by coding-form column, and hovering anywhere on a
Calculation, Extension or Control Specification names the field under the cursor (Factor 1,
Operation, Result Field, Decimal Positions, ...) and explains its entry for that line's
operation code. Completions are offered by column: operation codes in columns 28-32, fields,
vectors, special words and figurative constants in the factor and result columns (labels after
GOTO, subroutines after EXSR/CASxx), indicators in columns 9-17 and 54-59, and control levels
in 7-8. Accepting one overwrites the blanks after the cursor rather than shifting the rest of
the line, so the following columns stay aligned.

Column rulers make fixed-format source much easier to line up; for example, in settings.json:

    "[rpg]": { "editor.rulers": [5, 6, 8, 17, 27, 32, 42, 48, 53, 59, 74, 80] }

Language server
---------------
The extension builds `src/RPGCompiler.LanguageServer` (`dotnet build`) when it starts and runs
it from a per-session temp copy, so rebuilding the project never fails on a locked `.dll`.
Server logs go to the "RPGCompiler Language Server" output channel; after changing the server's
code, run **RPG: Restart Language Server**.

- Diagnostics (after a short pause in typing). Fixed format: the classic compiler's errors and
  warnings on the exact columns at fault (an undefined Factor 1, an invalid resulting
  indicator, an unmatched END, a type mismatch, ...). DSL: unbalanced IF/DO/BEGSR blocks,
  unrecognized or unimplemented statements and opcodes whose operands generate no code. For
  both, C# compile errors in the generated program are reported on the `.rpg` line that
  produced them - skipped while the RPG itself has errors, since those would only cascade.
- Completions: statement keywords/opcodes at the start of a line (with syntax and a
  description), and elsewhere declared variables, files, subroutines, TAG labels and `*INxx`
  indicators, with the likeliest kind first (subroutines after EXSR/CALL/CASxx, labels after
  GOTO, files after CHAIN/READ/...).
- Go to Definition (F12) on a variable, file, subroutine or label jumps to its
  DCL-/DEFN/DCLF-/BEGSR/TAG line.
- Hovers on an opcode show its syntax and description; on a symbol, its declaration.

Debugging
---------
Requires the C# extension (`ms-dotnettools.csharp`), which provides the `coreclr` debugger.

An `rpg` launch configuration builds `RPGCompiler.Console` (`dotnet build`), then launches it
under `coreclr` with `--debug` on the `.rpg` file. The console writes the generated program to
`.rpgcompiler/<name>.g.cs` next to the `.rpg` file and compiles it with a matching PDB, so you
can set breakpoints in that `.g.cs` file and step through it. Breakpoints are in the generated
C#, not the `.rpg` source. With `stopOnEntry` (the default), execution stops at the first line
of the generated `RunAsync()`, which is the easiest way to find the file on a first run.

    {
      "type": "rpg",
      "request": "launch",
      "name": "Debug RPG File",
      "program": "${file}",
      "stopOnEntry": true
    }

Optional attributes: `emitDir` (where the `.g.cs`/`.dll`/`.pdb` go), `cwd` (defaults to the
workspace folder, where `appsettings.json` is read from), `env` (e.g. `RPGCOMPILER_DB`,
`RPGCOMPILER_DB_PROVIDER`), `console` (defaults to `integratedTerminal` so `DSPLY` prompts can
read input), and `justMyCode` (default `true`).

Tasks can also be declared in `tasks.json`, with an optional `file` (defaults to `${file}`):

    {
      "type": "rpg",
      "command": "check",
      "file": "${workspaceFolder}/src/RPGCompiler.Console/sample.rpg",
      "problemMatcher": "$msCompile"
    }

Settings
--------
- `rpgcompiler.dotnetPath` (default `"dotnet"`) - path to the dotnet executable.
- `rpgcompiler.consoleProjectPath` (default `"src/RPGCompiler.Console"`) - path to the
  `RPGCompiler.Console` project, relative to the workspace folder.
- `rpgcompiler.languageServer.enabled` (default `true`) - run the language server.
- `rpgcompiler.languageServer.projectPath` (default `"src/RPGCompiler.LanguageServer"`) - the
  language server project, relative to the first workspace folder, built on startup.
- `rpgcompiler.languageServer.path` (default `""`) - a prebuilt
  `RPGCompiler.LanguageServer.dll` to run instead of building the project; use this when
  working outside the RPGCompiler repository.

Developing
----------
Requirements: Node.js and npm.

    npm install
    npm run compile

Then press F5 in VS Code (with this folder open) to launch an Extension Development Host with
the extension loaded, open an `.rpg` file, and run the "RPG: Compile and Run Current File"
command from the command palette.

To package a `.vsix` for local installation, install `@vscode/vsce` and run `vsce package`.
