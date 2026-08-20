import * as vscode from 'vscode';
import * as cp from 'child_process';
import * as path from 'path';

let outputChannel: vscode.OutputChannel;

export function activate(context: vscode.ExtensionContext): void {
    outputChannel = vscode.window.createOutputChannel('RPGCompiler');

    const compileAndRun = vscode.commands.registerCommand('rpgcompiler.compileAndRun', async () => {
        const editor = vscode.window.activeTextEditor;
        if (!editor) {
            vscode.window.showErrorMessage('RPGCompiler: no active editor.');
            return;
        }

        if (editor.document.languageId !== 'rpg') {
            const proceed = await vscode.window.showWarningMessage(
                'RPGCompiler: the active file is not recognized as an .rpg file. Run it anyway?',
                'Run Anyway',
                'Cancel'
            );
            if (proceed !== 'Run Anyway') {
                return;
            }
        }

        if (editor.document.isDirty) {
            await editor.document.save();
        }

        const filePath = editor.document.uri.fsPath;
        const workspaceFolder = vscode.workspace.getWorkspaceFolder(editor.document.uri);
        const cwd = workspaceFolder ? workspaceFolder.uri.fsPath : path.dirname(filePath);

        const config = vscode.workspace.getConfiguration('rpgcompiler', editor.document.uri);
        const dotnetPath = config.get<string>('dotnetPath', 'dotnet');
        const consoleProjectPath = config.get<string>('consoleProjectPath', 'src/RPGCompiler.Console');

        outputChannel.clear();
        outputChannel.show(true);
        outputChannel.appendLine(`RPGCompiler: compiling and running ${filePath}`);
        outputChannel.appendLine(`> ${dotnetPath} run --project ${consoleProjectPath} -- "${filePath}"`);
        outputChannel.appendLine('');

        const child = cp.spawn(dotnetPath, ['run', '--project', consoleProjectPath, '--', filePath], { cwd });

        child.stdout.on('data', (data: Buffer) => outputChannel.append(data.toString()));
        child.stderr.on('data', (data: Buffer) => outputChannel.append(data.toString()));

        child.on('error', (err: Error) => {
            outputChannel.appendLine(`Failed to launch dotnet: ${err.message}`);
            vscode.window.showErrorMessage(
                `RPGCompiler: failed to launch dotnet (${err.message}). Check the "rpgcompiler.dotnetPath" setting.`
            );
        });

        child.on('close', (code: number | null) => {
            outputChannel.appendLine('');
            outputChannel.appendLine(`Process exited with code ${code}`);
        });
    });

    context.subscriptions.push(compileAndRun, outputChannel);
}

export function deactivate(): void {
    // no-op: the output channel and command registration are disposed via context.subscriptions
}
