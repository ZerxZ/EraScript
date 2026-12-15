import * as fs from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';
import {
  LanguageClient,
  LanguageClientOptions,
  ServerOptions,
  State,
} from 'vscode-languageclient/node';

let client: LanguageClient | undefined;
let statusBarItem: vscode.StatusBarItem | undefined;
let outputChannel: vscode.OutputChannel | undefined;
let lifecycle = Promise.resolve();
let activeLaunch: string | undefined;

// A starting LanguageClient cannot be stopped. Serialize activation, restarts and shutdown.
function enqueue(change: () => Promise<void>): Promise<void> {
  const pending = lifecycle.then(change);
  lifecycle = pending.catch((err) => outputChannel?.appendLine(`[EraScript] ${err}`));
  return pending;
}

export async function activate(context: vscode.ExtensionContext): Promise<void> {
  outputChannel = vscode.window.createOutputChannel('EraScript Language Server');
  context.subscriptions.push(outputChannel);

  statusBarItem = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Right, 100);
  statusBarItem.command = 'erascript.restartServer';
  statusBarItem.tooltip = 'Click to restart the EraScript Language Server';
  context.subscriptions.push(statusBarItem);

  const fileWatcher = vscode.workspace.createFileSystemWatcher('**/{*.ers,*.erc,*.erk,*.lua,*.luarc.json,mod.json,stage-resources.json,erascript.schema.json}');
  context.subscriptions.push(fileWatcher);
  const refresh = (force = false) => enqueue(() => refreshClient(context, fileWatcher, force));

  context.subscriptions.push(
    vscode.commands.registerCommand('erascript.restartServer', async () => {
      await refresh(true);
      if (client?.state === State.Running) {
        vscode.window.showInformationMessage('EraScript Language Server restarted.');
      }
    })
  );

  context.subscriptions.push(
    vscode.workspace.onDidChangeConfiguration(async (e) => {
      if (
        e.affectsConfiguration('erascript.lsp.enable') ||
        e.affectsConfiguration('erascript.lsp.serverPath') ||
        e.affectsConfiguration('erascript.lsp.dotnetPath') ||
        e.affectsConfiguration('erascript.lsp.verbose')
      ) {
        await refresh();
      }
    })
  );

  await refresh();
}

export async function deactivate(): Promise<void> {
  await enqueue(stopClient);
}

async function refreshClient(context: vscode.ExtensionContext, fileWatcher: vscode.FileSystemWatcher, force: boolean): Promise<void> {
  const cfg = vscode.workspace.getConfiguration('erascript');
  if (!cfg.get<boolean>('lsp.enable', true)) {
    await stopClient();
    updateStatusBar('$(circle-slash) EraScript LSP: Off', true);
    return;
  }

  const dotnetPath = cfg.get<string>('lsp.dotnetPath', 'dotnet') || 'dotnet';
  const verbose = cfg.get<boolean>('lsp.verbose', false);
  const resolved = resolveServerLaunch(context, cfg.get<string>('lsp.serverPath', ''), dotnetPath, verbose);

  // VS Code can report configuration changes during startup even when the launch options are unchanged.
  const launch = JSON.stringify(resolved);
  if (!force && client?.state === State.Running && launch === activeLaunch) return;
  await stopClient();

  if (!resolved) {
    outputChannel?.appendLine(
      '[EraScript] Could not locate EraScript.Lsp.dll or src/EraScript.Lsp/EraScript.Lsp.csproj. ' +
        'Syntax highlighting remains active. Build EraScript.Lsp or configure "erascript.lsp.serverPath".'
    );
    updateStatusBar('$(warning) EraScript LSP: Not Found', true);
    return;
  }

  outputChannel?.appendLine(`[EraScript] Starting LSP: ${resolved.command} ${resolved.args.join(' ')}`);
  updateStatusBar('$(sync~spin) EraScript LSP', true);

  const serverOptions: ServerOptions = {
    command: resolved.command,
    args: resolved.args,
    options: {
      cwd: resolved.cwd,
    },
  };

  const clientOptions: LanguageClientOptions = {
    documentSelector: [
      { scheme: 'file', language: 'erascript' },
      { scheme: 'file', language: 'eraconfig' },
      { scheme: 'file', language: 'erakojo' },
      { scheme: 'untitled', language: 'erascript' },
      { scheme: 'untitled', language: 'eraconfig' },
      { scheme: 'untitled', language: 'erakojo' },
    ],
    synchronize: {
      configurationSection: 'erascript',
      fileEvents: fileWatcher,
    },
    outputChannel,
    initializationOptions: {
      actorConfigKinds: cfg.get<string[]>('actorConfigKinds', []),
      externalModules: cfg.get<Record<string, string>>('externalModules', {}),
      inlayHints: {
        enable: cfg.get<boolean>('inlayHints.enable', true),
      },
      diagnostics: {
        enableInfoHints: cfg.get<boolean>('diagnostics.enableInfoHints', true),
      },
    },
  };

  client = new LanguageClient(
    'erascript',
    'EraScript Language Server',
    serverOptions,
    clientOptions
  );

  client.onDidChangeState((ev) => {
    if (ev.newState === State.Running) {
      updateStatusBar('$(check) EraScript LSP', true);
    } else if (ev.newState === State.Starting) {
      updateStatusBar('$(sync~spin) EraScript LSP', true);
    } else {
      updateStatusBar('$(error) EraScript LSP', true);
    }
  });

  try {
    await client.start();
    activeLaunch = launch;
  } catch (err) {
    await stopClient();
    outputChannel?.appendLine(`[EraScript] Failed to start LSP: ${String(err)}`);
    updateStatusBar('$(error) EraScript LSP', true);
  }
}

async function stopClient(): Promise<void> {
  if (client) {
    const c = client;
    client = undefined;
    activeLaunch = undefined;
    try {
      await c.dispose();
    } catch (err) {
      outputChannel?.appendLine(`[EraScript] Failed to stop LSP: ${err}`);
    }
  }
}

function updateStatusBar(text: string, visible: boolean): void {
  if (!statusBarItem) return;
  statusBarItem.text = text;
  if (visible) {
    statusBarItem.show();
  } else {
    statusBarItem.hide();
  }
}

interface LaunchSpec {
  command: string;
  args: string[];
  cwd?: string;
}

function resolveServerLaunch(
  context: vscode.ExtensionContext,
  configuredPath: string,
  dotnetPath: string,
  verbose: boolean
): LaunchSpec | undefined {
  const extraArgs = verbose ? ['--verbose'] : [];

  // 1. User-configured path
  if (configuredPath && configuredPath.trim().length > 0) {
    const p = configuredPath.trim();
    if (fs.existsSync(p)) {
      if (p.toLowerCase().endsWith('.dll')) {
        return { command: dotnetPath, args: [p, ...extraArgs] };
      }
      return { command: p, args: extraArgs };
    }
  }

  // 2. Bundled server inside extension directory
  const bundledDll = path.join(context.extensionPath, 'server', 'EraScript.Lsp.dll');
  if (fs.existsSync(bundledDll)) {
    return { command: dotnetPath, args: [bundledDll, ...extraArgs] };
  }

  // 3. Workspace built DLL (Release / Debug)
  const folders = vscode.workspace.workspaceFolders ?? [];
  for (const folder of folders) {
    const root = folder.uri.fsPath;
    const candidates = [
      path.join(root, 'src', 'EraScript.Lsp', 'bin', 'Release', 'net10.0', 'EraScript.Lsp.dll'),
      path.join(root, 'src', 'EraScript.Lsp', 'bin', 'Debug', 'net10.0', 'EraScript.Lsp.dll'),
    ];
    for (const c of candidates) {
      if (fs.existsSync(c)) {
        return { command: dotnetPath, args: [c, ...extraArgs], cwd: root };
      }
    }

    const csproj = path.join(root, 'src', 'EraScript.Lsp', 'EraScript.Lsp.csproj');
    if (fs.existsSync(csproj)) {
      return {
        command: dotnetPath,
        args: ['run', '--project', csproj, '--', ...extraArgs],
        cwd: root,
      };
    }
  }

  return undefined;
}
