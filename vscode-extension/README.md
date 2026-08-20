RPGCompiler VS Code Extension
==============================

Editor support for the RPGCompiler DSL: `.rpg` file association, syntax highlighting, and a
"Compile and Run" command that invokes the `RPGCompiler.Console` project on the active file.

This is Phase 1 of the VS Code extension plan described in the repository root README's
Roadmap ("Editor and IDE integration"). Phase 2 (tasks/launch configurations for debugging
generated programs) and Phase 3 (a Language Server for diagnostics/completions/go-to-definition)
are not implemented yet.

Features
--------
- `.rpg` files are recognized as the "RPG" language, with syntax highlighting for both the
  modern free-form DSL keywords (`DCL-`, `EVAL-`, `IF-`, `CALL-`, `DBQ-`, `APICALL-`, ...) and
  the classical fixed-format opcodes (`ADD`, `Z-ADD`, `IFEQ`, `CASxx`, `CHAIN`, `DSPLY`, ...).
- Command palette / editor context menu: **RPG: Compile and Run Current File**. Saves the
  active file if dirty, then runs
  `dotnet run --project <consoleProjectPath> -- <activeFile>`
  from the workspace root, streaming output into an "RPGCompiler" output channel.

Settings
--------
- `rpgcompiler.dotnetPath` (default `"dotnet"`) - path to the dotnet executable.
- `rpgcompiler.consoleProjectPath` (default `"src/RPGCompiler.Console"`) - path to the
  `RPGCompiler.Console` project, relative to the workspace folder.

Developing
----------
Requirements: Node.js and npm.

    npm install
    npm run compile

Then press F5 in VS Code (with this folder open) to launch an Extension Development Host with
the extension loaded, open an `.rpg` file, and run the "RPG: Compile and Run Current File"
command from the command palette.

To package a `.vsix` for local installation, install `@vscode/vsce` and run `vsce package`.
