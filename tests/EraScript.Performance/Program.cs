using System.Diagnostics;
using EraScript;
using EraScript.Ast;
using EraScript.Lsp.Services;
using EraScript.Parsing;
using EraScript.Workspace;

const int samples = 21;
const int warmup = 4;
MeasureScriptEdit();
MeasureConfigProject(250, includeStartup: false);
MeasureConfigProject(1000, includeStartup: true);
MeasureOpenDocuments();
MeasureReferences();
MeasureStory();

static void MeasureScriptEdit()
{
    var project = new EraHotReloadManager().SetFile("base.ers", "export const offset = 1");
    const int count = 1000;
    for (int i = 0; i < count; i++)
        project.SetFile($"script{i}.ers", Script(i));
    if (!project.BuildInitialAsync().GetAwaiter().GetResult().Success)
        throw new InvalidOperationException("Initial build failed.");

    Measure($"Edit one of {count} importers", i =>
    {
        var result = project.ApplyChangeAsync("script0.ers", Script(i + 1)).GetAwaiter().GetResult();
        if (!result.Success || result.RecompiledFiles is not ["script0.ers"])
            throw new InvalidOperationException("Unexpected reload result.");
    });

    static string Script(int value) => $"import {{ offset }} from \"./base\"\nexport const answer = offset + {value}";
}

static void MeasureConfigProject(int count, bool includeStartup)
{
    var directory = Directory.CreateTempSubdirectory("EraScript.LargeProject.");
    try
    {
        var reload = includeStartup ? new EraHotReloadManager() : null;
        for (int i = 0; i < count; i++)
        {
            string path = $"item{i}.erc";
            string text = Item(i, 1);
            File.WriteAllText(Path.Combine(directory.FullName, path), text);
            reload?.SetFile(path, text);
        }

        if (reload is not null) MeasureConfigReload(reload, count);

        string entry = Path.Combine(directory.FullName, "item0.erc");
        EraLspWorkspace OpenWorkspace()
        {
            var workspace = new EraLspWorkspace();
            workspace.SetWorkspaceRoots([directory.FullName]);
            workspace.OpenDocument(entry, Item(0, 1));
            if (workspace.Items.Count != count || workspace.AnalyzeDocument(entry)?.CompileResult.Success != true)
                throw new InvalidOperationException("Incomplete workspace index.");
            return workspace;
        }

        if (includeStartup) Measure($"Open a workspace of {count} configs and analyze one", _ => OpenWorkspace());
        var workspace = OpenWorkspace();
        Measure($"Edit one of {count} indexed configs", i =>
        {
            workspace.UpdateDocument(entry, Item(0, i + 2));
            if (workspace.Items.Count != count || workspace.Items["key0"].DisplayName != $"item {i + 2}")
                throw new InvalidOperationException("Stale configuration index.");
        });
    }
    finally
    {
        directory.Delete(recursive: true);
    }

    static void MeasureConfigReload(EraHotReloadManager reload, int fileCount)
    {
        if (!reload.BuildInitialAsync().GetAwaiter().GetResult().Success)
            throw new InvalidOperationException("Initial configuration build failed.");
        Measure($"Reload one item in {fileCount} configs", i =>
        {
            var change = reload.ApplyChangeAsync("item0.erc", Item(0, i + 2)).GetAwaiter().GetResult();
            if (!change.Success || change.RecompiledFiles is not ["item0.erc"] ||
                !change.UpdatedUnits["item0.erc"].LuaCode.Contains($"item {i + 2}", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected configuration reload.");
        });
    }

    static string Item(int id, int value) => $"item(\"key{id}\")\n    set_name(\"item {value}\")\n    set_price({value})";
}

static void MeasureOpenDocuments()
{
    var directory = Directory.CreateTempSubdirectory("EraScript.Diagnostics.");
    try
    {
        var workspace = new EraLspWorkspace();
        workspace.SetWorkspaceRoots([directory.FullName]);
        var config = Path.Combine(directory.FullName, "menu.erc");
        workspace.OpenDocument(config, Item(0));
        var scripts = Enumerable.Range(0, 48).Select(i => Path.Combine(directory.FullName, $"scene{i}.ers")).ToArray();
        foreach (var script in scripts) workspace.OpenDocument(script, "export const total = 42");

        Measure($"Edit an item and request {scripts.Length} open scripts", i =>
        {
            workspace.UpdateDocument(config, Item(i + 1));
            if (workspace.AnalyzeDocument(config)?.CompileResult.Success != true)
                throw new InvalidOperationException("Configuration analysis failed.");
            foreach (var script in scripts)
                if (workspace.AnalyzeDocument(script)?.CompileResult.Success != true)
                    throw new InvalidOperationException("Script analysis failed.");
        });
    }
    finally
    {
        directory.Delete(recursive: true);
    }

    static string Item(int price) => $"item(\"coffee\")\n    set_price({price})";
}

static void MeasureReferences()
{
    const int count = 500;
    var directory = Directory.CreateTempSubdirectory("EraScript.References.");
    try
    {
        string entry = Path.Combine(directory.FullName, "base.ers");
        File.WriteAllText(entry, "export const offset = 1");
        string consumer = Path.Combine(directory.FullName, "use.ers");
        const string imported = "import { offset } from \"./base\"\nexport const total = offset + 1";
        File.WriteAllText(consumer, imported);
        for (int i = 2; i < count; i++)
            File.WriteAllText(Path.Combine(directory.FullName, $"script{i}.ers"), $"export const value{i} = {i}");

        var (workspace, features, doc) = Open();
        Measure($"First reference query in {count} scripts", _ => Check(1),
            prepare: () => (workspace, features, doc) = Open());
        Measure($"Find three references in {count} scripts", _ => Check(1));
        workspace.OpenDocument(consumer, imported);
        Measure($"Edit and find references in {count} scripts", i =>
        {
            int blankLines = i % 2;
            workspace.UpdateDocument(consumer, blankLines == 0 ? imported : "\n" + imported);
            Check(1 + blankLines);
        });

        (EraLspWorkspace, EraLspFeatures, AnalyzedDocument) Open()
        {
            var project = new EraLspWorkspace();
            project.SetWorkspaceRoots([directory.FullName]);
            return (project, new EraLspFeatures(project), project.AnalyzeDocument(EraLspWorkspace.FilePathToUri(entry))!);
        }

        void Check(int lastLine)
        {
            var hits = features.GetReferences(doc, new(0, 15));
            if (hits.Count != 3 || hits[^1].Range.Start.Line != lastLine)
                throw new InvalidOperationException("Unexpected script references.");
        }
    }
    finally
    {
        directory.Delete(recursive: true);
    }
}

static void MeasureStory()
{
    const int count = 2000;
    const string path = "morning.erk";
    var story = "@ALIAS 店长 = self.smile\r\n@KOJO opening\r\n" +
        string.Join("\r\n", Enumerable.Range(0, count).Select(i => i % 4 == 0
            ? $"    > 第 {i} 天，咖啡馆开门了。"
            : $"    店长: 早上好，这是今天的第 {i} 杯咖啡。"));
    var compiler = new EraCompiler();
    Measure($"Parse {count} lines of dialogue and narration", _ =>
    {
        var (file, errors) = ErkKojoParser.Parse(story, path, compiler.Catalog);
        if (errors.Count != 0 || file?.Declarations is not [FunctionDecl section] || section.Body.Statements.Count < count)
            throw new InvalidOperationException("Incomplete story parse. " + string.Join("\n", errors.Take(2)));
    });

    var compiled = compiler.Compile(story, path);
    if (!compiled.Success) throw new InvalidOperationException(string.Join("\n", compiled.Diagnostics.Take(2)));
    Measure($"Compile {count} lines from the in-memory cache", _ =>
    {
        if (!ReferenceEquals(compiled, compiler.Compile(story, path)))
            throw new InvalidOperationException("Expected a compiler cache hit.");
    });
}

// 只测同步操作。准备、初次构建、预热和临时文件清理不计入样本。
static void Measure(string name, Action<int> edit, Action? prepare = null)
{
    for (int i = 0; i < warmup; i++)
    {
        prepare?.Invoke();
        edit(i);
    }
    var elapsed = new double[samples];
    var allocated = new long[samples];
    for (int i = 0; i < samples; i++)
    {
        prepare?.Invoke();
        long start = Stopwatch.GetTimestamp();
        long before = GC.GetAllocatedBytesForCurrentThread();
        edit(i + warmup);
        allocated[i] = GC.GetAllocatedBytesForCurrentThread() - before;
        elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    Array.Sort(elapsed);
    Array.Sort(allocated);
    Console.WriteLine($"{name} | median of {samples} | {elapsed[samples / 2]:F3} ms | {allocated[samples / 2]:N0} B");
}
