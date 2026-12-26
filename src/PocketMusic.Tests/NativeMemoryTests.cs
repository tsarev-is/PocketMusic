using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace PocketMusic.Tests;

/// <summary>
/// Guards the process against the garbage collector crash of the release check of 12.12.2026 and against hand-offs of managed memory
/// to native code that nobody has reviewed.
/// </summary>
public sealed class NativeMemoryTests
{
    private const string Setting = "AndroidEnableSGenConcurrent";
    private const string Collector = "major=marksweep,nursery-size=32m";

    // Every place where memory or a callback of the app reaches native code, one entry per declaration or call site. Each one was
    // reviewed: managed memory is pinned only for the call (fixed, LibraryImport) and native code keeps no
    // pointer to it, the ONNX tensor stays pinned until its OrtValue is disposed after the run, SQLite functions are delegates the
    // connection keeps alive, the checkpoint of a comparison is a static function whose GCHandle lives until the call returns, and the
    // other pointers address native memory (codec buffers, Skia pixels, AllocHGlobal).
    private static readonly string[] ReviewedHandoffs =
    [
        "PocketMusic.Android/Analysis/OnnxEmbeddingModel.cs: ONNX tensor over a managed array in Run",
        "PocketMusic.Android/Analysis/OnnxRuntimeHost.cs: P/Invoke private static partial int SetVariable(string name, string value, int overwrite);",
        "PocketMusic.Android/Analysis/OnnxRuntimeHost.cs: P/Invoke private static partial nint GetVariable(string name);",
        "PocketMusic.Android/Analysis/PcmStreams.cs: address of a direct buffer in IsEncoderHeader",
        "PocketMusic.Android/Analysis/PcmStreams.cs: address of a direct buffer in Read",
        "PocketMusic.Android/Analysis/PcmStreams.cs: address of a direct buffer in Read",
        "PocketMusic.Core/Analysis/NativeAnalyzer.cs: P/Invoke private static partial int pm_compare(NativeAnalyzer current, NativeAnalyzer candidate, delegate* unmanaged[Cdecl]<nint, int> checkpoint,",
        "PocketMusic.Core/Analysis/NativeAnalyzer.cs: P/Invoke private static partial int pm_feed(NativeAnalyzer handle, float* pcm, nuint frames);",
        "PocketMusic.Core/Analysis/NativeAnalyzer.cs: P/Invoke private static partial int pm_finish(NativeAnalyzer handle, out Output output);",
        "PocketMusic.Core/Analysis/NativeAnalyzer.cs: P/Invoke private static partial int pm_free(nint handle);",
        "PocketMusic.Core/Analysis/NativeAnalyzer.cs: P/Invoke private static partial nint pm_analyzer_new(uint rate, uint channels);",
        "PocketMusic.Core/Analysis/NativeAnalyzer.cs: P/Invoke private static partial nint pm_comparison_new(uint rate, uint channels, int whole);",
        "PocketMusic.Core/Analysis/NativeAnalyzer.cs: P/Invoke private static partial nint pm_transition_new(uint rate, uint channels);",
        "PocketMusic.Core/Analysis/NativeAnalyzer.cs: native callback in (file)",
        "PocketMusic.Core/Analysis/NativeAnalyzer.cs: native callback in (file)",
        "PocketMusic.Core/Analysis/NativeAnalyzer.cs: pinned for a call in Feed",
        "PocketMusic.Core/Analysis/NativeAnalyzer.cs: pinned handle in Compare",
        "PocketMusic.Core/Analysis/Sound/NativeSpectrogram.cs: P/Invoke private static partial int pm_mel_feed(NativeSpectrogram handle, float* pcm, nuint frames);",
        "PocketMusic.Core/Analysis/Sound/NativeSpectrogram.cs: P/Invoke private static partial int pm_mel_finish(NativeSpectrogram handle, out Output output);",
        "PocketMusic.Core/Analysis/Sound/NativeSpectrogram.cs: P/Invoke private static partial int pm_mel_free(nint handle);",
        "PocketMusic.Core/Analysis/Sound/NativeSpectrogram.cs: P/Invoke private static partial nint pm_mel_new(uint recipe, uint rate, uint channels, nuint limit);",
        "PocketMusic.Core/Analysis/Sound/NativeSpectrogram.cs: pinned for a call in Feed",
        "PocketMusic.Core/Library/SmartPlaylists/SmartRuleCompiler.cs: SQLite function pm_shuffle in Compile",
        "PocketMusic.Core/Library/Ui/FolderTree.cs: SQLite function pm_normal_name in Register",
        "PocketMusic.Core/Library/Ui/FolderTree.cs: SQLite function pm_sort_name in Register",
        "PocketMusic.Core/Library/Ui/FolderTree.cs: SQLite function pm_tree_order in Register",
        "PocketMusic.Core/Platform/AtomicRename.cs: P/Invoke private static extern int Link(string oldPath, string newPath);",
        "PocketMusic.Core/Platform/AtomicRename.cs: P/Invoke private static extern int Rename(string oldPath, string newPath);",
        "PocketMusic.Core/Platform/AtomicRename.cs: P/Invoke private static extern int RenameAt2(int oldDirectory, string oldPath, int newDirectory, string newPath, uint flags);",
        "PocketMusic.Core/Search/SearchSql.cs: SQLite function pm_norm in Register",
        "PocketMusic.Core/Search/SearchSql.cs: SQLite function pm_translit in Register",
        "PocketMusic.Core/Search/SearchSql.cs: SQLite function pm_typos in Register",
        "PocketMusic/DesignSystem/AmbientColors.cs: pinned handle in CreatePicture",
        "PocketMusic/DesignSystem/Controls/BackgroundCache.cs: framebuffer over a pointer in BlurThumbnail",
        "PocketMusic/Search/SearchView.cs: framebuffer over a pointer in Average",
    ];

    private static readonly (string Kind, Regex Pattern)[] Handoffs =
    [
        ("pinned for a call", new(@"\bfixed\s*\(")),
        ("P/Invoke", new(@"\[(LibraryImport|DllImport)\(")),
        ("pinned handle", new(@"GCHandle\.Alloc|\.Pin\(\)")),
        ("native callback", new(@"GetFunctionPointerForDelegate|UnmanagedFunctionPointer|UnmanagedCallersOnly|delegate\*\s*unmanaged")),
        ("ONNX tensor over a managed array", new(@"CreateTensorValueFromMemory")),
        ("Skia over caller memory", new(@"SKData\.Create\(|InstallPixels|SKImage\.FromPixels\(|new SKPixmap\(")),
        ("address of a direct buffer", new(@"GetDirectBufferAddress|NewDirectByteBuffer")),
        ("framebuffer over a pointer", new(@"new LockedFramebuffer\(")),
        ("SQLite function", new(@"\.Create(Function|Aggregate|Collation)\(")),
    ];

    private static readonly Regex Member = new(
        @"^(?<indent>\s*)(?:(?:public|private|protected|internal|static|async|unsafe|override|virtual|sealed|partial|extern|readonly)\s+)+"
        + @"(?:[\w<>\[\],.?*]+\s+)?(?<name>\w+)\s*(?:<[^()]*>)?\s*\(");

    // The concurrent mark of Mono in .NET 10 can read object headers that the Java GC bridge tags during a nursery collection and crash
    // in "SGen worker" (dotnet/runtime#138167). The release check of 12.12.2026 met such a crash twice: first scan, radio, online search.
    [Test]
    public void AndroidApp_UsesTheSerialMajorCollectorInEveryConfiguration()
    {
        var project = XDocument.Load(RepositoryPaths.File("src", "PocketMusic.Android", "PocketMusic.Android.csproj"));
        var settings = project.Descendants(Setting).ToList();
        var otherBuildFiles = BuildFiles().Where(path => !path.EndsWith("PocketMusic.Android.csproj", StringComparison.Ordinal));

        Assert.Multiple(() =>
        {
            Assert.That(settings.Select(s => s.Value.Trim()), Is.EqualTo(new[] { "false" }));
            Assert.That(settings.Select(s => s.Attribute("Condition") ?? s.Parent?.Attribute("Condition")), Is.All.Null,
                "Debug and Release builds use the same collector.");
            Assert.That(otherBuildFiles.Where(path => BuildText(path).Contains(Setting, StringComparison.Ordinal)), Is.Empty,
                "Another build file must not switch the concurrent collector back on.");
            Assert.That(project.Descendants("AndroidEnvironment").Select(item => item.Attribute("Include")?.Value), Is.EqualTo(new[] { "environment.txt" }));
            Assert.That(otherBuildFiles.Where(path => Regex.IsMatch(BuildText(path), "AndroidEnvironment|MONO_GC_PARAMS")), Is.Empty,
                "Another environment could set MONO_GC_PARAMS to the concurrent collector again.");
            Assert.That(EnvironmentFiles().SelectMany(File.ReadAllLines).Select(line => line.Trim())
                    .Where(line => !line.StartsWith('#') && line.Contains("MONO_GC_PARAMS", StringComparison.Ordinal)),
                Is.EqualTo(new[] { "MONO_GC_PARAMS=" + Collector }), "The only environment names the serial collector and the size of the nursery.");
        });
    }

    // The environment the Android build packs into the app, for every ABI and configuration that was built.
    [Test, Category("AndroidBuild"), Explicit("Check the environment produced by the Android build.")]
    public void BuiltAndroidEnvironment_SelectsTheSerialMajorCollector()
    {
        var roots = Environment.GetEnvironmentVariable("POCKETMUSIC_ANDROID_OBJ");
        Assert.That(roots, Is.Not.Null.And.Not.Empty, "Specify the obj folders of the Android builds, separated by the path separator.");
        var files = roots!.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(root => Directory.EnumerateFiles(root, "environment.*.ll", SearchOption.AllDirectories))
            .ToList();

        Assert.That(files, Is.Not.Empty, "The Android build did not produce environment files there.");
        Assert.Multiple(() =>
        {
            foreach (var file in files)
                Assert.That(GcParams(File.ReadAllText(file)), Is.EqualTo(new[] { Collector }), file);
        });
    }

    [Test]
    public void NativeHandoffs_AreTheReviewedOnes()
    {
        var found = Inventory().Order(StringComparer.Ordinal).ToList();

        Assert.That(found, Is.EqualTo(ReviewedHandoffs.Order(StringComparer.Ordinal)),
            "A hand-off to native code changed: make sure managed memory stays pinned or copied while native code can use it, then update "
            + "the list. Found:" + Environment.NewLine + string.Join(Environment.NewLine, found));
    }

    // OrtValue pins the managed array until it is disposed: the value must outlive the run that reads it. The model code is compiled
    // into this assembly, so its IL shows where the value is disposed.
    [Test]
    public void OnnxTensors_AreDisposedAfterTheRun()
    {
        using var module = ModuleDefinition.ReadModule(typeof(NativeMemoryTests).Assembly.Location);
        var methods = module.GetTypes().SelectMany(type => type.Methods).Where(method => method.HasBody
            && method.Body.Instructions.Any(i => Calls(i, "OrtValue", "CreateTensorValueFromMemory"))).ToList();

        Assert.That(methods, Has.Count.EqualTo(1), "One method creates ONNX tensors over managed memory.");
        var body = methods[0].Body;
        var created = body.Instructions.Single(i => Calls(i, "OrtValue", "CreateTensorValueFromMemory"));
        var tensor = StoredLocal(created.Next);
        var run = body.Instructions.Where(i => Calls(i, "InferenceSession", "Run")).ToList();
        var disposals = body.Instructions
            .Where(i => i.Operand is MethodReference { Name: "Dispose", HasParameters: false } && i.Previous is { } p && LoadedLocal(p) == tensor)
            .ToList();

        Assert.That(tensor, Is.Not.Null, "The tensor is kept in a local.");
        Assert.That(run, Has.Count.EqualTo(1), "The tensor is read by one run.");
        Assert.That(disposals, Is.Not.Empty, "The tensor is disposed.");
        Assert.That(disposals.All(d => body.ExceptionHandlers.Any(h => h.HandlerType == ExceptionHandlerType.Finally
            && Within(d.Offset, h.HandlerStart, h.HandlerEnd) && Within(run[0].Offset, h.TryStart, h.TryEnd))), Is.True,
            "The tensor is disposed only in the finally block around the run.");
    }

    private static IEnumerable<string> Inventory()
    {
        var source = RepositoryPaths.File("src");
        foreach (var path in AppSources())
        {
            var file = Path.GetRelativePath(source, path).Replace('\\', '/');
            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (var (kind, pattern) in Handoffs.Where(h => h.Pattern.IsMatch(lines[i])))
                {
                    yield return kind switch
                    {
                        "P/Invoke" => $"{file}: {kind} {Declaration(lines, i)}",
                        "SQLite function" => $"{file}: {kind} {Regex.Match(lines[i], @"\(""(\w+)""").Groups[1].Value} in {Containing(lines, i)}",
                        _ => $"{file}: {kind} in {Containing(lines, i)}",
                    };
                }
            }
        }
    }

    // The declaration an interop attribute applies to, with its signature.
    private static string Declaration(string[] lines, int attribute)
    {
        var line = lines.Skip(attribute + 1).First(l => !l.TrimStart().StartsWith('['));
        return Regex.Replace(line.Trim(), @"\s+", " ");
    }

    // The member whose body holds line i: the nearest declaration above it with less indentation.
    private static string Containing(string[] lines, int i)
    {
        var indent = lines[i].Length - lines[i].TrimStart().Length;
        for (var j = i - 1; j >= 0; j--)
        {
            var match = Member.Match(lines[j]);
            if (match.Success && match.Groups["indent"].Length < indent) return match.Groups["name"].Value;
        }

        return "(file)";
    }

    private static IEnumerable<string> GcParams(string environment) =>
        Regex.Matches(environment, @"; \d+ \('MONO_GC_PARAMS'\)\s*ptr @[.\w]+, ; \d+ \('(?<value>[^']*)'\)")
            .Select(match => match.Groups["value"].Value);

    private static bool Calls(Instruction instruction, string type, string method) =>
        instruction.Operand is MethodReference reference && reference.Name == method && reference.DeclaringType.Name == type;

    private static int? StoredLocal(Instruction? instruction) => instruction?.OpCode.Code switch
    {
        Code.Stloc_0 => 0,
        Code.Stloc_1 => 1,
        Code.Stloc_2 => 2,
        Code.Stloc_3 => 3,
        Code.Stloc_S or Code.Stloc => ((VariableDefinition)instruction.Operand).Index,
        _ => null,
    };

    private static int? LoadedLocal(Instruction instruction) => instruction.OpCode.Code switch
    {
        Code.Ldloc_0 => 0,
        Code.Ldloc_1 => 1,
        Code.Ldloc_2 => 2,
        Code.Ldloc_3 => 3,
        Code.Ldloc_S or Code.Ldloc => ((VariableDefinition)instruction.Operand).Index,
        _ => null,
    };

    private static bool Within(int offset, Instruction start, Instruction? end) => offset >= start.Offset && (end is null || offset < end.Offset);

    private static IEnumerable<string> AppSources()
    {
        string[] projects = ["PocketMusic", "PocketMusic.Core", "PocketMusic.Android"];
        return projects.SelectMany(project => Directory.EnumerateFiles(RepositoryPaths.File("src", project), "*.cs", SearchOption.AllDirectories))
            .Where(path => !InBuildOutput(path));
    }

    private static IEnumerable<string> BuildFiles()
    {
        string[] patterns = ["*.csproj", "*.props", "*.targets"];
        return new[] { RepositoryPaths.File("src"), RepositoryPaths.File("build") }
            .SelectMany(root => patterns.SelectMany(pattern => Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)))
            .Where(path => !InBuildOutput(path));
    }

    // Files the Android build reads as AndroidEnvironment items by convention.
    private static IEnumerable<string> EnvironmentFiles() =>
        Directory.EnumerateFiles(RepositoryPaths.File("src"), "*", SearchOption.AllDirectories)
            .Where(path => !InBuildOutput(path) && (path.EndsWith(".env", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(path).StartsWith("environment", StringComparison.OrdinalIgnoreCase)));

    // The text of a build file without its comments, which may name the setting to explain it.
    private static string BuildText(string path)
    {
        var document = XDocument.Load(path);
        document.DescendantNodes().OfType<XComment>().ToList().ForEach(comment => comment.Remove());
        return document.ToString();
    }

    private static bool InBuildOutput(string path) => path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj");
}
