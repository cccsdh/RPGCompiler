import * as vscode from 'vscode';
import * as cp from 'child_process';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import { LanguageClient, LanguageClientOptions, ServerOptions, TransportKind } from 'vscode-languageclient/node';

let outputChannel: vscode.OutputChannel;
let languageClient: LanguageClient | undefined;
let serverOutputChannel: vscode.LogOutputChannel | undefined;

const CSHARP_EXTENSION_ID = 'ms-dotnettools.csharp';

interface RpgTaskDefinition extends vscode.TaskDefinition {
    command: 'run' | 'check';
    file?: string;
}

function getSettings(scope: vscode.Uri | vscode.WorkspaceFolder | undefined) {
    const config = vscode.workspace.getConfiguration('rpgcompiler', scope);
    return {
        dotnetPath: config.get<string>('dotnetPath', 'dotnet'),
        consoleProjectPath: config.get<string>('consoleProjectPath', 'src/RPGCompiler.Console')
    };
}

// The active editor's document, if it's an .rpg file (prompting to continue otherwise); saved first if dirty
async function getActiveRpgDocument(): Promise<vscode.TextDocument | undefined> {
    const editor = vscode.window.activeTextEditor;
    if (!editor) {
        vscode.window.showErrorMessage('RPGCompiler: no active editor.');
        return undefined;
    }

    if (editor.document.languageId !== 'rpg') {
        const proceed = await vscode.window.showWarningMessage(
            'RPGCompiler: the active file is not recognized as an .rpg file. Run it anyway?',
            'Run Anyway',
            'Cancel'
        );
        if (proceed !== 'Run Anyway') {
            return undefined;
        }
    }

    if (editor.document.isDirty) {
        await editor.document.save();
    }
    return editor.document;
}

export function activate(context: vscode.ExtensionContext): void {
    outputChannel = vscode.window.createOutputChannel('RPGCompiler');

    const compileAndRun = vscode.commands.registerCommand('rpgcompiler.compileAndRun', async () => {
        const document = await getActiveRpgDocument();
        if (!document) {
            return;
        }

        const filePath = document.uri.fsPath;
        const workspaceFolder = vscode.workspace.getWorkspaceFolder(document.uri);
        const cwd = workspaceFolder ? workspaceFolder.uri.fsPath : path.dirname(filePath);
        const { dotnetPath, consoleProjectPath } = getSettings(document.uri);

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

    const debugCurrentFile = vscode.commands.registerCommand('rpgcompiler.debugCurrentFile', async () => {
        const document = await getActiveRpgDocument();
        if (!document) {
            return;
        }
        await vscode.debug.startDebugging(vscode.workspace.getWorkspaceFolder(document.uri), {
            type: 'rpg',
            request: 'launch',
            name: 'Debug RPG File',
            program: document.uri.fsPath,
            stopOnEntry: true
        });
    });

    const restartLanguageServer = vscode.commands.registerCommand('rpgcompiler.restartLanguageServer', async () => {
        await stopLanguageServer();
        await startLanguageServer();
    });

    context.subscriptions.push(
        compileAndRun,
        debugCurrentFile,
        restartLanguageServer,
        outputChannel,
        vscode.debug.registerDebugConfigurationProvider('rpg', new RpgDebugConfigurationProvider()),
        vscode.tasks.registerTaskProvider('rpg', new RpgTaskProvider()),
        vscode.workspace.onDidChangeConfiguration(async e => {
            if (['rpgcompiler.languageServer', 'rpgcompiler.dotnetPath'].some(key => e.affectsConfiguration(key))) {
                await stopLanguageServer();
                await startLanguageServer();
            }
        })
    );

    void startLanguageServer();
}

export function deactivate(): Thenable<void> | undefined {
    // the output channel and command registrations are disposed via context.subscriptions
    return stopLanguageServer();
}

// Per-session copy of the language server's build output, so rebuilding the project (e.g. from
// another VS Code window, or after editing the server) isn't blocked by the running server's
// locked .dll files
const serverShadowDir = path.join(os.tmpdir(), `rpgcompiler-ls-${process.pid}`);

// in-flight startLanguageServer call, so overlapping starts/stops (activation, restarts, setting
// changes) don't build or launch the server twice
let serverStarting: Promise<void> | undefined;

function startLanguageServer(): Promise<void> {
    serverStarting ??= startLanguageServerCore().finally(() => (serverStarting = undefined));
    return serverStarting;
}

// Starts the RPGCompiler language server (diagnostics, completions, go-to-definition, hovers):
// either a prebuilt server .dll from "rpgcompiler.languageServer.path", or the project at
// "rpgcompiler.languageServer.projectPath", built with dotnet build first
async function startLanguageServerCore(): Promise<void> {
    const config = vscode.workspace.getConfiguration('rpgcompiler');
    if (!config.get<boolean>('languageServer.enabled', true) || languageClient) {
        return;
    }
    const folder = vscode.workspace.workspaceFolders?.[0];
    const { dotnetPath } = getSettings(folder);

    let serverDll: string;
    const prebuilt = config.get<string>('languageServer.path', '');
    if (prebuilt) {
        serverDll = folder ? path.resolve(folder.uri.fsPath, prebuilt) : prebuilt;
        if (!fs.existsSync(serverDll)) {
            vscode.window.showErrorMessage(`RPGCompiler: language server not found at ${serverDll} ("rpgcompiler.languageServer.path").`);
            return;
        }
    } else {
        const projectSetting = config.get<string>('languageServer.projectPath', 'src/RPGCompiler.LanguageServer');
        const projectPath = folder ? path.resolve(folder.uri.fsPath, projectSetting) : undefined;
        if (!folder || !projectPath || !fs.existsSync(projectPath)) {
            outputChannel.appendLine(
                `RPGCompiler: language server project not found (${projectPath ?? projectSetting}); ` +
                    'set "rpgcompiler.languageServer.path" or "rpgcompiler.languageServer.projectPath" to enable it.'
            );
            return;
        }
        const built = await buildProject(folder, projectPath, 'language server', vscode.ProgressLocation.Window);
        if (!built) {
            return;
        }
        try {
            fs.rmSync(serverShadowDir, { recursive: true, force: true });
            fs.cpSync(path.dirname(built), serverShadowDir, { recursive: true });
            serverDll = path.join(serverShadowDir, path.basename(built));
        } catch (err) {
            outputChannel.appendLine(`RPGCompiler: couldn't copy the language server to ${serverShadowDir} (${err}); running it in place.`);
            serverDll = built;
        }
    }

    const serverOptions: ServerOptions = { command: dotnetPath, args: [serverDll], transport: TransportKind.stdio };
    serverOutputChannel ??= vscode.window.createOutputChannel('RPGCompiler Language Server', { log: true });
    const clientOptions: LanguageClientOptions = {
        documentSelector: [
            { scheme: 'file', language: 'rpg' },
            { scheme: 'untitled', language: 'rpg' }
        ],
        outputChannel: serverOutputChannel
    };
    languageClient = new LanguageClient('rpgcompiler', 'RPGCompiler Language Server', serverOptions, clientOptions);
    try {
        await languageClient.start();
    } catch (err) {
        vscode.window.showErrorMessage(`RPGCompiler: the language server failed to start (${err}).`);
        languageClient = undefined;
    }
}

async function stopLanguageServer(): Promise<void> {
    await serverStarting;
    const client = languageClient;
    languageClient = undefined;
    if (client) {
        try {
            await client.stop();
        } catch {
            // already stopped or never started
        }
    }
    try {
        fs.rmSync(serverShadowDir, { recursive: true, force: true });
    } catch {
        // best effort: the server process may still be releasing its files
    }
}

// Resolves an "rpg" launch configuration into a "coreclr" one (debugged by the C# extension) that
// runs RPGCompiler.Console with --debug on the .rpg file. The console writes the generated C# to
// disk with a matching PDB, so breakpoints can be set in and stepped through the generated .g.cs.
class RpgDebugConfigurationProvider implements vscode.DebugConfigurationProvider {
    provideDebugConfigurations(): vscode.DebugConfiguration[] {
        return [
            {
                type: 'rpg',
                request: 'launch',
                name: 'Debug RPG File',
                program: '${file}',
                stopOnEntry: true
            }
        ];
    }

    async resolveDebugConfiguration(
        folder: vscode.WorkspaceFolder | undefined,
        config: vscode.DebugConfiguration
    ): Promise<vscode.DebugConfiguration | undefined> {
        // F5 with no launch.json: debug the active .rpg file
        if (!config.type && !config.request && !config.name) {
            const editor = vscode.window.activeTextEditor;
            if (!editor || editor.document.languageId !== 'rpg') {
                return undefined;
            }
            config = this.provideDebugConfigurations()[0];
        }
        config.program ??= '${file}';

        if (!vscode.extensions.getExtension(CSHARP_EXTENSION_ID)) {
            const choice = await vscode.window.showErrorMessage(
                'RPGCompiler: debugging generated programs requires the C# extension (ms-dotnettools.csharp).',
                'Install C# Extension'
            );
            if (choice) {
                await vscode.commands.executeCommand('workbench.extensions.installExtension', CSHARP_EXTENSION_ID);
            }
            return undefined;
        }

        const activeFile = vscode.window.activeTextEditor?.document.uri.fsPath;
        const baseDir = folder?.uri.fsPath ?? (activeFile ? path.dirname(activeFile) : undefined);
        if (!baseDir) {
            vscode.window.showErrorMessage('RPGCompiler: open a workspace folder or an .rpg file to debug.');
            return undefined;
        }

        const { consoleProjectPath } = getSettings(folder);
        const consoleDll = await buildProject(folder, path.resolve(baseDir, consoleProjectPath), 'console project');
        if (!consoleDll) {
            return undefined;
        }

        const args: string[] = [config.program, config.stopOnEntry ? '--break' : '--debug'];
        if (config.emitDir) {
            args.push('--emit-dir', config.emitDir);
        }

        return {
            type: 'coreclr',
            request: 'launch',
            name: config.name ?? 'Debug RPG File',
            program: consoleDll,
            args,
            cwd: config.cwd ?? baseDir,
            env: config.env,
            // integratedTerminal (not internalConsole) so DSPLY prompts can read keyboard input
            console: config.console ?? 'integratedTerminal',
            justMyCode: config.justMyCode ?? true,
            stopAtEntry: false
        };
    }
}

// Builds a .NET project and returns the path of its built .dll, or undefined (after reporting
// the failure) if the build fails
async function buildProject(
    folder: vscode.WorkspaceFolder | undefined,
    projectPath: string,
    description: string,
    progressLocation: vscode.ProgressLocation = vscode.ProgressLocation.Notification
): Promise<string | undefined> {
    const { dotnetPath } = getSettings(folder);
    const args = ['build', projectPath, '-nologo', '-getProperty:TargetPath'];
    const cwd = path.dirname(projectPath);

    outputChannel.appendLine(`> ${dotnetPath} ${args.join(' ')}`);
    const result = await vscode.window.withProgress(
        { location: progressLocation, title: `RPGCompiler: building ${description}...` },
        () =>
            new Promise<{ code: number | null; stdout: string; error?: Error }>(resolve => {
                let stdout = '';
                const child = cp.spawn(dotnetPath, args, { cwd });
                child.stdout.on('data', (data: Buffer) => (stdout += data.toString()));
                child.stderr.on('data', (data: Buffer) => (stdout += data.toString()));
                child.on('error', (error: Error) => resolve({ code: null, stdout, error }));
                child.on('close', (code: number | null) => resolve({ code, stdout }));
            })
    );

    // with -getProperty, a successful build prints only the property value (the .dll path)
    const targetPath = result.stdout.trim().split(/\r?\n/).pop()?.trim();
    if (result.code === 0 && targetPath && fs.existsSync(targetPath)) {
        return targetPath;
    }

    outputChannel.appendLine(result.error ? `Failed to launch dotnet: ${result.error.message}` : result.stdout);
    outputChannel.show(true);
    vscode.window.showErrorMessage(
        result.error
            ? `RPGCompiler: failed to launch dotnet (${result.error.message}). Check the "rpgcompiler.dotnetPath" setting.`
            : `RPGCompiler: building the ${description} (${projectPath}) failed - see the RPGCompiler output channel.`
    );
    return undefined;
}

// Provides "rpg" tasks: "run" compiles and runs an .rpg file in a terminal; "check" only compiles
// it (via --no-run --debug, so compile errors point into the generated .g.cs and are picked up by
// the $msCompile problem matcher)
class RpgTaskProvider implements vscode.TaskProvider {
    provideTasks(): vscode.Task[] {
        const tasks: vscode.Task[] = [];
        for (const folder of vscode.workspace.workspaceFolders ?? []) {
            tasks.push(this.createTask({ type: 'rpg', command: 'run' }, folder));
            tasks.push(this.createTask({ type: 'rpg', command: 'check' }, folder));
        }
        return tasks;
    }

    resolveTask(task: vscode.Task): vscode.Task | undefined {
        const definition = task.definition as RpgTaskDefinition;
        if (definition.command !== 'run' && definition.command !== 'check') {
            return undefined;
        }
        const folder = typeof task.scope === 'object' ? task.scope : undefined;
        return this.createTask(definition, folder);
    }

    private createTask(definition: RpgTaskDefinition, folder: vscode.WorkspaceFolder | undefined): vscode.Task {
        const { dotnetPath, consoleProjectPath } = getSettings(folder);
        const file = definition.file ?? '${file}';
        const args = ['run', '--project', consoleProjectPath, '--', file];
        if (definition.command === 'check') {
            args.push('--no-run', '--debug');
        }

        const task = new vscode.Task(
            definition,
            folder ?? vscode.TaskScope.Workspace,
            `${definition.command} ${definition.file ?? 'current file'}`,
            'rpg',
            new vscode.ProcessExecution(dotnetPath, args, { cwd: folder?.uri.fsPath ?? '${workspaceFolder}' }),
            '$msCompile'
        );
        if (definition.command === 'check') {
            task.group = vscode.TaskGroup.Build;
        }
        return task;
    }
}
