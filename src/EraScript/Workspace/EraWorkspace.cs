using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.FileSystem;
using EraScript.LuaInterop;
using EraScript.Semantics;
using EraScript.Workspace.Build;

namespace EraScript.Workspace;

/// <summary>
/// 借鉴 Jai 语言 <c>compiler_create_workspace</c> 的编译工作台：
/// 支持 <c>.erc</c>（角色/配置）→ <c>.ers</c>（通用脚本）→ <c>.erk</c>（角色口上）三层顺序编译，
/// 自动将 <c>.erc</c> 声明的 <c>trait</c>/<c>chara</c> 注入编译器类型目录，支持消息拦截、动态 <c>AddBuildString</c> 与多格式本地化导出。
/// </summary>
public sealed class EraWorkspace
{
    private sealed class DelegateSourceGenerator(string name, Func<EraGeneratorContext, CancellationToken, ValueTask> run)
        : IAsyncEraSourceGenerator
    {
        public string Name => name;
        public ValueTask ExecuteAsync(EraGeneratorContext context, CancellationToken ct = default) => run(context, ct);
    }

    private sealed class SyncSourceGeneratorAdapter(IEraSourceGenerator inner) : IAsyncEraSourceGenerator
    {
        public string Name => inner.Name;
        public ValueTask ExecuteAsync(EraGeneratorContext context, CancellationToken ct = default)
        {
            inner.Execute(context);
            return ValueTask.CompletedTask;
        }
    }

    private readonly List<Action<EraWorkspaceMessage>> _syncListeners = [];
    private readonly List<Func<EraWorkspaceMessage, CancellationToken, ValueTask>> _asyncListeners = [];
    private readonly List<IAsyncEraSourceGenerator> _generators = [];
    private EraVirtualFileSystem? _autoVirtualFs;

    internal BuildQueue Inputs { get; } = new();
    internal IReadOnlyList<IAsyncEraSourceGenerator> Generators => _generators;

    public string Name { get; }
    public EraWorkspaceOptions Options { get; }
    public EraCompiler Compiler { get; }

    private EraWorkspace(string name, EraWorkspaceOptions? options)
    {
        Name = name;
        Options = options ?? new EraWorkspaceOptions();
        Compiler = new EraCompiler(Options.Catalog ?? HostTypeCatalog.CreateDefault())
        {
            DiagnosticOptions = Options.Diagnostics,
        };
    }

    public static EraWorkspace Create(string name, EraWorkspaceOptions? options = null) =>
        new(name, options);

    /// <summary>为当前工作台绑定自定义沙箱虚拟文件系统（例如纯内存 VFS 或带外部模块挂载的 <see cref="EraVirtualFileSystem"/>）。</summary>
    public EraWorkspace UseFileSystem(IEraFileSystem fileSystem)
    {
        Options.FileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _autoVirtualFs = fileSystem as EraVirtualFileSystem;
        return this;
    }

    /// <summary>显式挂载一个外部只读模块目录到 <c>@alias/...</c> 命名空间（未挂载的外部路径默认受 <c>ERA226</c> 拦截）。</summary>
    public EraWorkspace MountExternalModule(string alias, string physicalDirectory)
    {
        var vfs = EnsureCompositeVirtualFileSystem();
        vfs.MountExternalDirectory(alias, physicalDirectory);
        return this;
    }

    /// <summary>显式挂载一个外部只读虚拟文件系统到 <c>@alias/...</c> 命名空间。</summary>
    public EraWorkspace MountExternalModule(string alias, IEraFileSystem externalFileSystem)
    {
        var vfs = EnsureCompositeVirtualFileSystem();
        vfs.MountExternal(alias, externalFileSystem);
        return this;
    }

    /// <summary>获取当前生效的虚拟文件系统（若配置了 <see cref="EraWorkspaceOptions.BaseDirectory"/> 自动构建沙箱牢笼）。</summary>
    public IEraFileSystem? GetEffectiveFileSystem()
    {
        if (Options.FileSystem is not null) return Options.FileSystem;
        if (_autoVirtualFs is null && !string.IsNullOrWhiteSpace(Options.BaseDirectory) && Directory.Exists(Options.BaseDirectory))
        {
            _autoVirtualFs = EraVirtualFileSystem.CreateSandboxedDirectory(Options.BaseDirectory, readOnly: true);
        }

        return _autoVirtualFs;
    }

    private EraVirtualFileSystem EnsureCompositeVirtualFileSystem()
    {
        if (Options.FileSystem is EraVirtualFileSystem existing) return existing;
        if (_autoVirtualFs is not null)
        {
            Options.FileSystem = _autoVirtualFs;
            return _autoVirtualFs;
        }

        var vfs = Options.FileSystem is not null
            ? new EraVirtualFileSystem(Options.FileSystem)
            : !string.IsNullOrWhiteSpace(Options.BaseDirectory) && Directory.Exists(Options.BaseDirectory)
                ? EraVirtualFileSystem.CreateSandboxedDirectory(Options.BaseDirectory, readOnly: true)
                : EraVirtualFileSystem.CreateInMemory(readOnly: false);

        _autoVirtualFs = vfs;
        Options.FileSystem = vfs;
        return vfs;
    }

    /// <summary>
    /// 定义编译期常量（供工作台内所有 `.ers` 的 <c>#assert</c> 与 <c>#run</c> 直接访问）。
    /// </summary>
    public EraWorkspace Define(string name, object? value)
    {
        Options.ComptimeDefines[name] = value;
        return this;
    }

    /// <summary>
    /// 读取 <c>.luarc.json</c>：自动同步 <c>runtime.version</c> 到 <see cref="EraWorkspaceOptions.TargetLua"/>，
    /// 加载 <c>runtime.builtin</c> 启用的 Lua 内置库、扫描 <c>workspace.library</c> 中所有 <c>.lua</c> 注解与普通脚本并自动推导类型。
    /// </summary>
    public EraWorkspace UseLuaRc(string luaRcPath = ".luarc.json", bool loadStdLib = true)
    {
        string resolved = ResolvePath(luaRcPath);
        var rc = LuaRcConfig.LoadFromFile(resolved);
        if (rc.RuntimeVersion is { } target)
        {
            Options.TargetLua = target;
        }

        rc.ApplyTo(Compiler.Catalog, loadStdLib);
        rc.ApplyDiagnosticsTo(Options.Diagnostics);
        return this;
    }

    /// <summary>加载 Lua 内置标准库类型签名（用于面向外部标准 Lua 运行时的独立 <c>.ers</c> 项目）。</summary>
    public EraWorkspace UseLuaStdLib(LuaTarget? target = null, IReadOnlyDictionary<string, string>? builtinOverrides = null)
    {
        Compiler.Catalog.UseLuaStdLib(target ?? Options.TargetLua, builtinOverrides);
        return this;
    }

    /// <summary>加载单个 <c>.lua</c> 文件或整个 Lua 目录（自动解析 EmmyLua/LuaLS 注解并推导无注解模块类型）。</summary>
    public EraWorkspace AddLuaLibrary(string pathOrDirectory, bool recursive = true)
    {
        string resolved = ResolvePath(pathOrDirectory);
        if (File.Exists(resolved))
        {
            Compiler.Catalog.LoadLuaFile(resolved);
        }
        else if (Directory.Exists(resolved))
        {
            Compiler.Catalog.LoadLuaDirectory(resolved, recursive);
        }
        else
        {
            throw new FileNotFoundException($"工作台 '{Name}' 找不到 Lua 库路径: {resolved}");
        }

        return this;
    }

    /// <summary>
    /// 注册 EraScript 源代码生成器（纯 C# 零反射），可在编译流水线中扫描 AST 并产出 <c>partial class</c> / 常量等源码。
    /// </summary>
    public EraWorkspace AddGenerator(IEraSourceGenerator generator)
    {
        ArgumentNullException.ThrowIfNull(generator);
        _generators.Add(new SyncSourceGeneratorAdapter(generator));
        return this;
    }

    public EraWorkspace AddGenerator(IAsyncEraSourceGenerator generator)
    {
        ArgumentNullException.ThrowIfNull(generator);
        _generators.Add(generator);
        return this;
    }

    public EraWorkspace AddGenerator(string name, Action<EraGeneratorContext> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _generators.Add(new DelegateSourceGenerator(name, (ctx, _) =>
        {
            execute(ctx);
            return ValueTask.CompletedTask;
        }));
        return this;
    }

    public EraWorkspace AddAsyncGenerator(string name, Func<EraGeneratorContext, CancellationToken, ValueTask> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _generators.Add(new DelegateSourceGenerator(name, execute));
        return this;
    }

    /// <summary>
    /// 订阅工作台编译消息流（对齐 Jai <c>compiler_begin_intercept</c>）。
    /// 回调内可调用 <see cref="AddBuildString"/> 动态向当前工作台追加新的 `.ers` 代码！
    /// </summary>
    public EraWorkspace OnMessage(Action<EraWorkspaceMessage> listener)
    {
        _syncListeners.Add(listener);
        return this;
    }

    /// <summary>
    /// 异步订阅工作台编译消息流（供 `build.ers` 等脚本元编程拦截器使用）。
    /// </summary>
    public EraWorkspace OnMessageAsync(Func<EraWorkspaceMessage, CancellationToken, ValueTask> listener)
    {
        _asyncListeners.Add(listener);
        return this;
    }

    internal async ValueTask NotifyAsync(EraWorkspaceMessage message, CancellationToken ct)
    {
        foreach (var listener in _syncListeners) listener(message);
        foreach (var listener in _asyncListeners) await listener(message, ct);
    }

    /// <summary>
    /// 添加磁盘上的 `.ers` 源文件（对齐 Jai <c>add_build_file</c>）。
    /// </summary>
    public EraWorkspace AddBuildFile(string filePath, string? virtualPath = null)
    {
        if (Options.FileSystem is not null && !Path.IsPathRooted(filePath))
        {
            string normalized = Options.FileSystem.NormalizePath(filePath);
            string vfsSource = Options.FileSystem.ReadAllText(normalized);
            return AddBuildString(virtualPath ?? normalized, vfsSource);
        }

        string resolved = ResolvePath(filePath);
        string source = File.ReadAllText(resolved);
        string baseRel = ComputeVirtualPath(resolved);
        string vpath = virtualPath ?? baseRel;
        Inputs.Enqueue(vpath, source, baseRel);
        return this;
    }

    /// <summary>
    /// 批量扫描目录下所有源码文件并加入工作台。
    /// 当 <paramref name="searchPattern"/> 为 <c>null</c> 或 <c>"*"</c> 时，自动发现全部 <c>.erc</c>、<c>.erk</c> 与 <c>.ers</c> 文件。
    /// </summary>
    public EraWorkspace AddBuildDirectory(string directoryPath, string? searchPattern = null, bool recursive = true)
    {
        if (Options.FileSystem is not null && !Path.IsPathRooted(directoryPath))
        {
            string vdir = Options.FileSystem.NormalizePath(directoryPath);
            if (!Options.FileSystem.DirectoryExists(vdir))
            {
                throw new DirectoryNotFoundException($"工作台 '{Name}' 在虚拟文件系统中找不到源码目录: {vdir}");
            }

            string pattern = string.IsNullOrWhiteSpace(searchPattern) ? "*" : searchPattern;
            foreach (string vfile in Options.FileSystem.EnumerateFiles(vdir, pattern, recursive))
            {
                if ((string.IsNullOrWhiteSpace(searchPattern) || searchPattern == "*") &&
                    !EraFileKindExtensions.IsSupportedExtension(vfile))
                {
                    continue;
                }

                AddBuildString(vfile, Options.FileSystem.ReadAllText(vfile));
            }

            return this;
        }

        string resolvedDir = ResolvePath(directoryPath);
        if (!Directory.Exists(resolvedDir))
        {
            throw new DirectoryNotFoundException($"工作台 '{Name}' 找不到源码目录: {resolvedDir}");
        }

        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        IEnumerable<string> files;
        if (string.IsNullOrWhiteSpace(searchPattern) || searchPattern == "*")
        {
            files = Directory.EnumerateFiles(resolvedDir, "*.*", option)
                .Where(EraFileKindExtensions.IsSupportedExtension)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            files = Directory.GetFiles(resolvedDir, searchPattern, option)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        }

        foreach (string file in files)
        {
            string rel = Path.GetRelativePath(resolvedDir, file).Replace('\\', '/');
            AddBuildFile(file, rel);
        }

        return this;
    }

    /// <summary>仅扫描角色与静态数据目录（<c>*.erc</c>）。</summary>
    public EraWorkspace AddDataDirectory(string directoryPath, bool recursive = true) =>
        AddBuildDirectory(directoryPath, "*.erc", recursive);

    /// <summary>仅扫描角色与静态数据目录（<c>*.erc</c>，<see cref="AddDataDirectory"/> 的兼容别名）。</summary>
    public EraWorkspace AddConfigDirectory(string directoryPath, bool recursive = true) =>
        AddDataDirectory(directoryPath, recursive);

    /// <summary>仅扫描通用逻辑脚本目录（<c>*.ers</c>）。</summary>
    public EraWorkspace AddScriptDirectory(string directoryPath, bool recursive = true) =>
        AddBuildDirectory(directoryPath, "*.ers", recursive);

    /// <summary>仅扫描角色口上目录（<c>*.erk</c>）。</summary>
    public EraWorkspace AddKojoDirectory(string directoryPath, bool recursive = true) =>
        AddBuildDirectory(directoryPath, "*.erk", recursive);

    /// <summary>
    /// 直接向工作台注入内存源码（对齐 Jai <c>add_build_string</c>）。
    /// 支持在编译拦截回调中被动态调用，同一轮 <see cref="BuildAsync"/> 会按 <c>.erc → .ers → .erk</c> 分层顺序自动消费！
    /// </summary>
    public EraWorkspace AddBuildString(string virtualPath, string source)
    {
        Inputs.Enqueue(virtualPath, source);
        return this;
    }

    /// <summary>
    /// 同步执行整个工作台编译流水线。
    /// </summary>
    public EraWorkspaceBuildResult Build() => BuildAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// 异步执行整个工作台编译流水线（按 <c>.erc</c> → <c>.ers</c> → <c>.erk</c> 分层编译，
    /// 层内自动构建 <c>import</c>/<c>include</c> 依赖 DAG 并拓扑排序、检测循环依赖（<c>ERA220</c>）与未解析导出（<c>ERA221</c>）、
    /// 静态合并 <c>.erc</c> 跨文件 <c>include</c>/<c>defaults</c>，支持编译中动态 <c>AddBuildString</c> 与多格式本地化落盘）。
    /// </summary>
    public ValueTask<EraWorkspaceBuildResult> BuildAsync(CancellationToken ct = default) =>
        new BuildSession(this, writeFiles: true, ct).RunAsync();

    /// <summary>执行与构建相同的检查和内存发射，保持宿主选项不变，禁用工作台文件输出。</summary>
    public async ValueTask<EraWorkspaceCheckReport> CheckAsync(CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var build = await new BuildSession(this, writeFiles: false, ct).RunAsync();
        return EraWorkspaceCheckReport.FromBuild(build, sw.ElapsedMilliseconds);
    }

    private string ResolvePath(string path) =>
        Path.IsPathRooted(path) || string.IsNullOrWhiteSpace(Options.BaseDirectory)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(Options.BaseDirectory, path));

    private string ComputeVirtualPath(string fullPath) =>
        !string.IsNullOrWhiteSpace(Options.BaseDirectory)
            ? Path.GetRelativePath(Options.BaseDirectory, fullPath).Replace('\\', '/')
            : Path.GetFileName(fullPath);
}
