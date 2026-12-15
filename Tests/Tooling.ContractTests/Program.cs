using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Cehpalon.Engine.Composition;
using Cehpalon.Engine.Tooling;

var checks = new List<object>();
var failures = 0;
var runRoot = Path.Combine(Path.GetTempPath(), "cehpalon-tooling-contracts-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(runRoot);
var engineRoot = FindEngineRoot();
var ordinal = 0;
string[] expectedFiles = ["Catalog.cs", "Consumer.csproj", "NuGet.Config", "Program.cs", "README.md", "appsettings.json", "appsettings.off.json", "engine-source.json", "global.json"];
string[] sourcePaths =
[
    "Directory.Packages.props", "NuGet.Config", "global.json",
    "src/Cehpalon.Engine.Core/Cehpalon.Engine.Core.csproj", "src/Cehpalon.Engine.Core/Contracts.cs",
    "src/Cehpalon.Engine.Core/OperationRegistry.cs", "src/Cehpalon.Engine.Core/OperationResult.cs", "src/Cehpalon.Engine.Core/packages.lock.json",
    "src/Cehpalon.Engine.Composition/Cehpalon.Engine.Composition.csproj", "src/Cehpalon.Engine.Composition/CompositionCompiler.cs",
    "src/Cehpalon.Engine.Composition/Contracts.cs", "src/Cehpalon.Engine.Composition/PlanActivator.cs", "src/Cehpalon.Engine.Composition/packages.lock.json",
    "src/Cehpalon.Engine.CodeGeneration/Cehpalon.Engine.CodeGeneration.csproj", "src/Cehpalon.Engine.CodeGeneration/NuGet.Config",
    "src/Cehpalon.Engine.CodeGeneration/OperationRegistryGenerator.cs", "src/Cehpalon.Engine.CodeGeneration/packages.lock.json"
];

void Assert(bool condition, string message = "Assertion failed")
{
    if (!condition) throw new InvalidOperationException(message);
}

void Check(string name, Action test)
{
    try { test(); checks.Add(new { name, passed = true }); }
    catch (Exception error) { failures++; checks.Add(new { name, passed = false, detail = error.ToString() }); }
}

string Scope()
{
    var path = Path.Combine(runRoot, (++ordinal).ToString("D3"));
    Directory.CreateDirectory(path);
    return path;
}

CliResult Invoke(string[] arguments, IToolingFileSystem? fileSystem = null)
{
    using var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
    using var error = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
    var code = fileSystem is null ? CliApplication.Run(arguments, output, error) : CliApplication.Run(arguments, output, error, fileSystem);
    return new(code, output.ToString(), error.ToString());
}
CliResult Run(params string[] arguments) => Invoke(arguments);

void AssertDiagnostic(CliResult result, string code, string? redacted = null, string? nestedCode = null)
{
    Assert(result.Code == 2, "Expected validation exit 2.");
    Assert(result.Output.Length == 0, "Validation errors must not write to stdout.");
    if (redacted is not null)
        Assert(!result.Error.Contains(redacted, StringComparison.Ordinal), "Diagnostic echoed rejected input.");
    using var json = JsonDocument.Parse(result.Error);
    var error = json.RootElement;
    Assert(error.GetProperty("success").ValueKind == JsonValueKind.False);
    Assert(error.GetProperty("code").GetString() == code, "Unexpected diagnostic code; expected " + code);
    Assert(!string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
    if (nestedCode is not null)
    {
        var diagnostics = error.GetProperty("diagnostics");
        Assert(diagnostics.EnumerateArray().Any(diagnostic => diagnostic.GetProperty("code").GetString() == nestedCode));
        Assert(diagnostics.EnumerateArray().All(diagnostic => diagnostic.GetProperty("path").GetString() == "$.Cehpalon"
            && !string.IsNullOrWhiteSpace(diagnostic.GetProperty("message").GetString())));
    }
}

string[] NewArguments(string target, string name = "Demo", string? root = null)
    => ["new", "--name", name, "--output", target, "--engine-root", root ?? engineRoot];

Dictionary<string, string> Snapshot(string root)
    => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .ToDictionary(path => Path.GetRelativePath(root, path).Replace('\\', '/'),
            path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), StringComparer.Ordinal);

void SameSnapshot(Dictionary<string, string> before, string root)
{
    var after = Snapshot(root);
    Assert(before.Count == after.Count && before.All(pair => after.TryGetValue(pair.Key, out var hash) && hash == pair.Value),
        "Unexpected file creation, deletion or content change.");
}

void AssertNoPublish(string parent, string target)
{
    Assert(!Directory.Exists(target) && !File.Exists(target), "A rejected request published a target.");
    Assert(!Directory.EnumerateFileSystemEntries(parent).Any(), "A rejected request left owned files or staging directories.");
}

string CreateSourceFixture(string parent, bool includeSmallApi = false)
{
    var root = Path.Combine(parent, "Cehpalon-Engine");
    Directory.CreateDirectory(Path.Combine(root, ".git"));
    Directory.CreateDirectory(Path.Combine(parent, "Cehpalon-Engine-Docs", ".git"));
    Directory.CreateDirectory(Path.Combine(parent, "Cehpalon-Engine-Samples", ".git"));
    var requiredPaths = includeSmallApi ? sourcePaths.Concat(SmallApiTemplateFiles.SourcePaths) : sourcePaths;
    foreach (var relative in requiredPaths)
    {
        var target = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(Path.Combine(engineRoot, relative.Replace('/', Path.DirectorySeparatorChar)), target);
    }
    return root;
}

void UsageWithoutFiles(params string[] arguments)
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    var expanded = arguments.Select(value => value == "$output" ? target : value == "$engine" ? engineRoot : value).ToArray();
    var result = Run(expanded);
    Assert(result.Code == 2, "Expected usage/config exit 2; got " + result.Code);
    Assert(!string.IsNullOrWhiteSpace(result.Error), "Rejected usage must provide a diagnostic.");
    AssertNoPublish(parent, target);
}

Check("top-level-introspection-json-and-no-filesystem-work", () =>
{
    var parent = Scope();
    var sentinel = Path.Combine(parent, "keep.txt");
    File.WriteAllText(sentinel, "Owned introspection fixture.");
    var before = Snapshot(parent);
    var previousDirectory = Directory.GetCurrentDirectory();

    (string Output, string Version) ReadIntrospection(string label, string[] arguments, bool expectCommands = false)
    {
        var writes = 0;
        var moves = 0;
        var fileSystem = new DelegatingFileSystem((_, _) => writes++, (_, _) => moves++);
        var result = Invoke(arguments, fileSystem);
        Assert(writes == 0 && moves == 0, $"{label}: must not write or publish through the filesystem seam.");
        Assert(Directory.EnumerateFileSystemEntries(parent).SequenceEqual([sentinel]), $"{label}: working directory entries changed.");
        SameSnapshot(before, parent);
        Assert(result.Code == 0 && result.Error.Length == 0, $"{label}: expected exit 0 and empty stderr; got exit {result.Code}.");
        Assert(result.Output.EndsWith(Environment.NewLine, StringComparison.Ordinal)
            && result.Output[..^Environment.NewLine.Length].IndexOfAny(['\r', '\n']) < 0,
            $"{label}: expected exactly one newline-terminated JSON stdout line.");
        using var document = JsonDocument.Parse(result.Output);
        var root = document.RootElement;
        Assert(root.GetProperty("success").ValueKind == JsonValueKind.True, $"{label}: expected success: true.");
        var version = root.GetProperty("version").GetString();
        Assert(!string.IsNullOrWhiteSpace(version), $"{label}: expected a nonempty version string.");
        if (expectCommands)
            Assert(root.GetProperty("commands").EnumerateArray().Select(command => command.GetString()).SequenceEqual([
                "new --name <ASCIIUpperIdentifier> --output <new-directory> --engine-root <existing-checkout> [--profile portable-request-reply|small-api]",
                "validate --config <file> [--profile portable-request-reply|small-api]", "--help", "--version"
            ]), $"{label}: unexpected top-level command inventory.");
        return (result.Output, version!);
    }

    try
    {
        Directory.SetCurrentDirectory(parent);
        var help = ReadIntrospection("--help", ["--help"], expectCommands: true);
        var noArgs = ReadIntrospection("no arguments", []);
        var version = ReadIntrospection("--version", ["--version"]);
        Assert(help.Version == noArgs.Version && help.Version == version.Version, "All top-level introspection forms must report the same version.");
        Assert(noArgs.Output == help.Output, "No arguments must produce byte-for-byte identical stdout to standalone --help.");
    }
    finally
    {
        Directory.SetCurrentDirectory(previousDirectory);
    }
});

JsonDocument ReadCommandHelp(string command)
{
    var writes = 0;
    var moves = 0;
    var fileSystem = new DelegatingFileSystem((_, _) => writes++, (_, _) => moves++);
    var result = Invoke([command, "--help"], fileSystem);
    Assert(writes == 0 && moves == 0, "Command help must not write or publish through the filesystem seam.");
    Assert(result.Code == 0 && result.Error.Length == 0, "Expected exit 0 and empty stderr for command help; got " + result.Code);
    Assert(result.Output.EndsWith(Environment.NewLine, StringComparison.Ordinal)
        && result.Output[..^Environment.NewLine.Length].IndexOfAny(['\r', '\n']) < 0,
        "Expected exactly one JSON stdout line.");
    return JsonDocument.Parse(result.Output);
}

void AssertHelpHeader(JsonElement help, string command, string usage, string example)
{
    Assert(help.GetProperty("success").GetBoolean());
    Assert(help.GetProperty("command").GetString() == command);
    Assert(!string.IsNullOrWhiteSpace(help.GetProperty("description").GetString()));
    Assert(help.GetProperty("usage").GetString() == usage);
    Assert(help.GetProperty("profiles").EnumerateArray().Select(profile => profile.GetString())
        .SequenceEqual(["portable-request-reply", "small-api"]));
    Assert(help.GetProperty("defaultProfile").GetString() == "portable-request-reply");
    Assert(help.GetProperty("example").GetString() == example);
}

Dictionary<string, string> ReadHelpOptions(JsonElement help, params string[] requiredOptions)
{
    var options = help.GetProperty("options").EnumerateArray().ToDictionary(option => option.GetProperty("name").GetString()!);
    Assert(options.Count == requiredOptions.Length + 1, "Help must list only this command's options.");
    Assert(!options["--profile"].GetProperty("required").GetBoolean());
    foreach (var name in requiredOptions)
        Assert(options[name].GetProperty("required").GetBoolean(), "Help must mark " + name + " as required.");
    return options.ToDictionary(option => option.Key, option => option.Value.GetProperty("description").GetString()!);
}

Check("new-command-help-lists-scaffold-options-and-constraints", () =>
{
    using var json = ReadCommandHelp("new");
    var help = json.RootElement;
    AssertHelpHeader(help, "new",
        "cehpalon new --name <ASCIIUpperIdentifier> --output <new-directory> --engine-root <existing-checkout> [--profile portable-request-reply|small-api]",
        "cehpalon new --name DemoApp --output ./DemoApp --engine-root ./Cehpalon-Engine");
    var options = ReadHelpOptions(help, "--name", "--output", "--engine-root");
    Assert(options["--name"].Contains("[A-Z][A-Za-z0-9]{0,63}", StringComparison.Ordinal)
        && options["--name"].Contains("DOS device names", StringComparison.Ordinal));
    Assert(options["--output"].Contains("existing parent", StringComparison.Ordinal)
        && options["--output"].Contains("no overwrite", StringComparison.Ordinal)
        && options["--output"].Contains(".local", StringComparison.Ordinal));
    Assert(options["--engine-root"].Contains("existing Engine checkout", StringComparison.Ordinal)
        && options["--engine-root"].Contains("required source inputs", StringComparison.Ordinal)
        && options["--engine-root"].Contains("MSBuild", StringComparison.Ordinal));
});

Check("validate-command-help-lists-config-policy-and-no-activation", () =>
{
    using var json = ReadCommandHelp("validate");
    var help = json.RootElement;
    AssertHelpHeader(help, "validate", "cehpalon validate --config <file> [--profile portable-request-reply|small-api]",
        "cehpalon validate --config ./DemoApp/appsettings.json");
    Assert(help.GetProperty("description").GetString()!.Contains("without activating", StringComparison.Ordinal));
    var options = ReadHelpOptions(help, "--config");
    Assert(options["--config"].Contains("JSON file", StringComparison.Ordinal)
        && options["--config"].Contains("strict UTF-8", StringComparison.Ordinal)
        && options["--config"].Contains("1048576 bytes", StringComparison.Ordinal)
        && options["--config"].Contains("BOM", StringComparison.Ordinal));
});

const string rejectedHelpInput = "rejected-command-help-input-fixture";
foreach (var invocation in new (string Name, string Code, string[] Arguments)[]
{
    ("new-help-extra-argument", "usage.option", ["new", "--help", rejectedHelpInput]),
    ("validate-help-extra-argument", "usage.option", ["validate", "--help", rejectedHelpInput]),
    ("validate-help-as-config-value", "usage.value", ["validate", "--config", "--help"]),
    ("new-help-as-output-value", "usage.value", ["new", "--output", "--help"]),
    ("validate-help-after-config-path", "usage.option", ["validate", "--config", "./" + rejectedHelpInput + ".json", "--help"]),
    ("new-help-command-is-case-sensitive", "usage.command", ["New", "--help"]),
    ("validate-help-option-is-case-sensitive", "usage.option", ["validate", "--HELP"])
})
    Check(invocation.Name, () => AssertDiagnostic(Run(invocation.Arguments), invocation.Code, rejectedHelpInput));

const string requiredInput = "RequiredOptionInputFixture";
const string newOptionError = "Unknown option; use cehpalon new --help.";
const string validateOptionError = "Unknown option; use cehpalon validate --help.";
const string commandError = "Unknown command or extra arguments to --help/--version; use cehpalon --help.";
const string profileGuidance = "Supported profiles are portable-request-reply and small-api; omit --profile to use portable-request-reply.";
const string newProfileError = profileGuidance + " See cehpalon new --help.";
const string validateProfileError = profileGuidance + " See cehpalon validate --help.";
const string configValueError = "Option --config requires one nonempty value; use cehpalon validate --help.";
const string outputValueError = "Option --output requires one nonempty value; use cehpalon new --help.";
const string validateProfileValueError = "Option --profile requires one nonempty value; use cehpalon validate --help.";
const string nextOption = "--unrecognized-" + requiredInput;
var requiredOptionDiagnostics = new (string Name, string[] Arguments, int Exit, string Code, string Message)[]
{
    ("new-missing-name", ["new", "--output", "$target", "--engine-root", "$source"],
        2, "usage.required", "Missing required option --name; use cehpalon new --help."),
    ("new-missing-output", ["new", "--engine-root", "$source", "--name", requiredInput],
        2, "usage.required", "Missing required option --output; use cehpalon new --help."),
    ("new-missing-engine-root-before-output-parent-check", ["new", "--name", requiredInput, "--output", "$nested"],
        2, "usage.required", "Missing required option --engine-root; use cehpalon new --help."),
    ("validate-missing-config", ["validate", "--profile", "small-api"],
        2, "usage.required", "Missing required option --config; use cehpalon validate --help."),
    ("new-missing-name-before-profile-and-other-missing-options", ["new", "--profile", requiredInput],
        2, "usage.required", "Missing required option --name; use cehpalon new --help."),
    ("new-missing-output-before-missing-engine-root", ["new", "--name", requiredInput],
        2, "usage.required", "Missing required option --output; use cehpalon new --help."),
    ("new-invalid-name-before-profile-and-output", ["new", "--name", "invalid-" + requiredInput, "--profile", requiredInput],
        2, "usage.name", "Use [A-Z][A-Za-z0-9]{0,63}, excluding reserved DOS device names."),
    ("new-invalid-profile-before-output", ["new", "--name", requiredInput, "--profile", requiredInput],
        2, "usage.profile", newProfileError),
    ("new-output-namespace-before-missing-engine-root", ["new", "--name", requiredInput, "--output", @"\\?\C:\" + requiredInput],
        3, "path.namespace", "Windows device and extended path namespaces are not supported."),
    ("validate-invalid-profile-before-missing-config", ["validate", "--profile", requiredInput],
        2, "usage.profile", validateProfileError),
    ("new-malformed-output-before-missing-name", ["new", "--output", " "], 2, "usage.value", outputValueError),
    ("validate-malformed-config-is-not-missing", ["validate", "--config"], 2, "usage.value", configValueError),
    ("new-duplicate-before-missing-name", ["new", "--output", "$target", "--output", "$nested"],
        2, "usage.duplicate", "Option --output must not be repeated; use cehpalon new --help."),
    ("new-mixed-help-before-missing-output", ["new", "--name", requiredInput, "--help"], 2, "usage.option", newOptionError),
    ("validate-mixed-help-before-missing-config", ["validate", "--profile", "small-api", "--help"], 2, "usage.option", validateOptionError),
    ("validate-unknown-argument-before-missing-config", ["validate", "--" + requiredInput, "value"], 2, "usage.option", validateOptionError)
};
var optionValueDiagnostics = new (string Name, string[] Arguments, int Exit, string Code, string Message)[]
{
    ("option-value-validate-profile-before-next-option-and-config-read", ["validate", "--config", "$config", "--profile", nextOption],
        2, "usage.value", validateProfileValueError),
    ("option-value-validate-config-followed-by-help-is-not-command-help", ["validate", "--config", "--help"],
        2, "usage.value", configValueError),
    ("option-value-new-empty-name", ["new", "--name", "", "--output", "$target", "--engine-root", "$source"],
        2, "usage.value", "Option --name requires one nonempty value; use cehpalon new --help."),
    ("option-value-new-missing-engine-root", ["new", "--name", requiredInput, "--output", "$target", "--engine-root"],
        2, "usage.value", "Option --engine-root requires one nonempty value; use cehpalon new --help."),
    ("option-value-new-profile-before-next-option-and-source-read", ["new", "--name", requiredInput, "--output", "$target", "--engine-root", "$source", "--profile", nextOption],
        2, "usage.value", "Option --profile requires one nonempty value; use cehpalon new --help."),
    ("option-value-validate-malformed-repeat-before-duplicate-and-config-read", ["validate", "--config", "$config", "--config"],
        2, "usage.value", configValueError)
};
var duplicateOptionDiagnostics = new (string Name, string[] Arguments, int Exit, string Code, string Message)[]
{
    ("duplicate-option-new-name", ["new", "--name", "First" + requiredInput, "--output", "$target", "--engine-root", "$engine", "--name", "Second" + requiredInput],
        2, "usage.duplicate", "Option --name must not be repeated; use cehpalon new --help."),
    ("duplicate-option-new-engine-root", ["new", "--name", "Demo", "--output", "$target", "--engine-root", "$source", "--engine-root", "$nested"],
        2, "usage.duplicate", "Option --engine-root must not be repeated; use cehpalon new --help."),
    ("duplicate-option-new-profile", ["new", "--name", "Demo", "--output", "$target", "--engine-root", "$source", "--profile", "portable-request-reply", "--profile", "small-api"],
        2, "usage.duplicate", "Option --profile must not be repeated; use cehpalon new --help."),
    ("duplicate-option-validate-config", ["validate", "--config", "$config", "--config", "$nested"],
        2, "usage.duplicate", "Option --config must not be repeated; use cehpalon validate --help."),
    ("duplicate-option-validate-profile", ["validate", "--config", "$config", "--profile", "small-api", "--profile", "portable-request-reply"],
        2, "usage.duplicate", "Option --profile must not be repeated; use cehpalon validate --help."),
    ("duplicate-option-new-blank-second-value", ["new", "--output", "$target", "--output", " \t"],
        2, "usage.value", outputValueError),
    ("duplicate-option-validate-option-like-second-value", ["validate", "--config", "$config", "--config", nextOption],
        2, "usage.value", configValueError),
    ("duplicate-option-validate-earlier-unknown-stays-unknown", ["validate", "--config", "$config", nextOption, requiredInput, "--config", "$nested"],
        2, "usage.option", validateOptionError),
    ("duplicate-option-new-case-variant-is-unknown", ["new", "--output", "$target", "--Output", "$nested"],
        2, "usage.option", newOptionError)
};
var unknownArgumentDiagnostics = new (string Name, string[] Arguments, int Exit, string Code, string Message)[]
{
    ("unknown-argument-new-before-source-read", ["new", "--name", requiredInput, "--output", "$target", "--engine-root", "$source", nextOption, requiredInput + "Value"],
        2, "usage.option", newOptionError),
    ("unknown-positional-argument-validate-before-config-read", ["validate", "--config", "$config", requiredInput + "Positional"],
        2, "usage.option", validateOptionError),
    ("unknown-top-level-command", ["unknown-" + requiredInput, "--config", "$config"],
        2, "usage.command", commandError),
    ("extra-argument-to-global-help", ["--help", "new", nextOption, requiredInput + "Value"],
        2, "usage.command", commandError),
    ("extra-argument-to-global-version", ["--version", "validate", "--config", "$config"],
        2, "usage.command", commandError)
};
var profileDiagnostics = new (string Name, string[] Arguments, int Exit, string Code, string Message)[]
{
    ("new-unsupported-profile-before-source-read", ["new", "--name", "Demo", "--output", "$target", "--engine-root", "$source", "--profile", requiredInput],
        2, "usage.profile", newProfileError),
    ("new-profile-case-variant-before-source-path-check", ["new", "--name", "Demo", "--output", "$target", "--engine-root", "$namespace", "--profile", "Portable-request-reply"],
        2, "usage.profile", newProfileError),
    ("validate-unsupported-profile-before-config-read", ["validate", "--config", "$config", "--profile", requiredInput],
        2, "usage.profile", validateProfileError),
    ("validate-profile-case-variant-before-config-path-check", ["validate", "--config", "$namespace", "--profile", "Small-api"],
        2, "usage.profile", validateProfileError),
    ("new-unknown-option-before-unsupported-profile", ["new", "--name", "Demo", "--profile", requiredInput, nextOption, "value"],
        2, "usage.option", newOptionError),
    ("validate-duplicate-option-before-unsupported-profile", ["validate", "--profile", requiredInput, "--profile", "small-api"],
        2, "usage.duplicate", "Option --profile must not be repeated; use cehpalon validate --help.")
};
foreach (var scenario in requiredOptionDiagnostics
    .Select(test => (Name: "required-option-" + test.Name, test.Arguments, test.Exit, test.Code, test.Message))
    .Concat(optionValueDiagnostics).Concat(duplicateOptionDiagnostics).Concat(unknownArgumentDiagnostics).Concat(profileDiagnostics))
{
    Check(scenario.Name, () =>
    {
        var parent = Scope();
        var target = Path.Combine(parent, requiredInput);
        var arguments = scenario.Arguments.Select(value => value switch
        {
            "$target" => target,
            "$nested" => Path.Combine(target, "nested"),
            "$source" => Path.Combine(parent, requiredInput + "Source"),
            "$engine" => engineRoot,
            "$config" => Path.Combine(parent, requiredInput + ".json"),
            "$namespace" => @"\\?\C:\" + requiredInput,
            _ => value
        }).ToArray();
        var writes = 0;
        var moves = 0;
        var fileSystem = new DelegatingFileSystem((_, _) => writes++, (_, _) => moves++);
        var result = Invoke(arguments, fileSystem);
        Assert(writes == 0 && moves == 0, "Rejected usage must not write or publish through the filesystem seam.");
        AssertNoPublish(parent, target);
        Assert(result.Code == scenario.Exit && result.Output.Length == 0, "Expected rejection with no stdout and exit " + scenario.Exit);
        Assert(!result.Error.Contains(requiredInput, StringComparison.Ordinal), "Diagnostic echoed user-supplied input.");
        if (scenario.Code is "usage.value" or "usage.duplicate")
            AssertDiagnostic(result, scenario.Code);
        var expected = $$"""{"success":false,"code":"{{scenario.Code}}","message":"{{scenario.Message}}"}""";
        Assert(result.Error == expected + Environment.NewLine, "Expected exactly one stderr JSON line: " + expected);
    });
}

foreach (var invocation in new (string Name, string[] Arguments)[]
{
    ("unknown-command", ["launch"]),
    ("help-extra-argument", ["--help", "extra"]),
    ("version-extra-argument", ["--version", "extra"]),
    ("new-missing-options", ["new"]),
    ("new-missing-output-value", ["new", "--name", "Demo", "--output"]),
    ("new-missing-engine-root", ["new", "--name", "Demo", "--output", "$output"]),
    ("new-unknown-option", ["new", "--name", "Demo", "--output", "$output", "--engine-root", "$engine", "--start", "true"]),
    ("new-duplicate-name", ["new", "--name", "Demo", "--name", "Other", "--output", "$output", "--engine-root", "$engine"]),
    ("new-duplicate-output", ["new", "--name", "Demo", "--output", "$output", "--output", "$output", "--engine-root", "$engine"]),
    ("new-duplicate-engine-root", ["new", "--name", "Demo", "--output", "$output", "--engine-root", "$engine", "--engine-root", "$engine"]),
    ("new-duplicate-profile", ["new", "--name", "Demo", "--output", "$output", "--engine-root", "$engine", "--profile", "portable-request-reply", "--profile", "portable-request-reply"]),
    ("new-unsupported-profile", ["new", "--name", "Demo", "--output", "$output", "--engine-root", "$engine", "--profile", "durable-distributed"]),
    ("new-positional-trailer", ["new", "--name", "Demo", "--output", "$output", "--engine-root", "$engine", "extra"]),
    ("validate-missing-config", ["validate"]),
    ("validate-missing-value", ["validate", "--config"]),
    ("validate-unknown-option", ["validate", "--config", "$output", "--unknown", "value"]),
    ("validate-duplicate-config", ["validate", "--config", "$output", "--config", "$output"])
})
{
    Check(invocation.Name, () => UsageWithoutFiles(invocation.Arguments));
}

foreach (var scenario in new (string Name, string Code, string[] ProfileArguments)[]
{
    ("unsupported", "usage.profile", ["--profile", "rejected-profile-fixture"]),
    ("duplicate", "usage.duplicate", ["--profile", "small-api", "--profile", "rejected-profile-fixture"]),
    ("missing-value", "usage.value", ["--profile"])
})
{
    Check("validate-profile-diagnostic-" + scenario.Name, () =>
    {
        var parent = Scope();
        var config = Path.Combine(parent, "missing.json");
        const string rejectedProfile = "rejected-profile-fixture";
        AssertDiagnostic(Run(["validate", "--config", config, .. scenario.ProfileArguments]), scenario.Code,
            scenario.ProfileArguments.Contains(rejectedProfile, StringComparer.Ordinal) ? rejectedProfile : null);
        AssertNoPublish(parent, config);
    });
}

foreach (var name in new[] { "", "lower", "0Demo", "With-Dash", "With.Space", "With Space", "../Escape", "A/B", "A\\B", "ไทย", "Demo\nInjected", "CON", "PRN", "AUX", "NUL", "LPT9", "Com1", new string('A', 65) })
{
    var description = name.Length > 20 ? "length-" + name.Length : name.Replace("\n", "\\n", StringComparison.Ordinal);
    Check("invalid-name-before-publish-" + description, () =>
    {
        var parent = Scope();
        var target = Path.Combine(parent, "output");
        var result = Run(NewArguments(target, name));
        Assert(result.Code == 2, "Invalid name should be usage error, got " + result.Code);
        AssertNoPublish(parent, target);
    });
}

Check("maximum-name-length-supported", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    var result = Run(NewArguments(target, new string('A', 64)));
    Assert(result.Code == 0 && Directory.Exists(target), "64-character name was rejected: " + result.Error);
});

Check("scaffold-does-not-run-build-or-services", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    var result = Run(NewArguments(target));
    Assert(result.Code == 0 && result.Error.Length == 0, "Scaffold failed: " + result.Error);
    var files = Snapshot(target);
    Assert(files.Keys.Order(StringComparer.Ordinal).SequenceEqual(expectedFiles.Order(StringComparer.Ordinal)),
        "Generated file set differs from the bounded nine-file contract: " + string.Join(",", files.Keys));
    Assert(!Directory.EnumerateDirectories(target, "*", SearchOption.AllDirectories).Any(path =>
        new[] { "bin", "obj", ".git", "node_modules" }.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)),
        "Generation must not build, restore or initialize other tools.");
    foreach (var path in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories))
    {
        var bytes = File.ReadAllBytes(path);
        Assert(bytes.Length > 0, "Empty generated file.");
        Assert(!(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF), "UTF8 BOM is not deterministic template encoding.");
        _ = new UTF8Encoding(false, true).GetString(bytes);
    }
});

Check("same-options-generate-identical-relative-file-bytes", () =>
{
    var parent = Scope();
    var first = Path.Combine(parent, "first");
    var second = Path.Combine(parent, "second");
    var omitted = Run(NewArguments(first));
    var explicitProfile = Run([.. NewArguments(second), "--profile", "portable-request-reply"]);
    foreach (var result in new[] { omitted, explicitProfile })
    {
        Assert(result.Code == 0 && result.Error.Length == 0);
        using var json = JsonDocument.Parse(result.Output);
        Assert(json.RootElement.GetProperty("profile").GetString() == "portable-request-reply");
    }
    var expected = Snapshot(first);
    SameSnapshot(expected, second);
});

foreach (var failAfterWrite in new[] { false, true })
{
    for (var writeNumber = 1; writeNumber <= expectedFiles.Length; writeNumber++)
    {
        var failedWrite = writeNumber;
        Check($"write-failure-{failedWrite}-{(failAfterWrite ? "after" : "before")}-cleans-only-owned-stage", () =>
        {
            var parent = Scope();
            var target = Path.Combine(parent, "output");
            var neighbor = Path.Combine(parent, "neighbor.bin");
            File.WriteAllBytes(neighbor, [0, 255, 10, 13, 71]);
            var before = Snapshot(parent);
            var physical = new PhysicalToolingFileSystem();
            var calls = 0;
            var moves = 0;
            var fileSystem = new DelegatingFileSystem(
                (path, bytes) =>
                {
                    calls++;
                    if (calls == failedWrite && !failAfterWrite) throw new IOException("SUPER_SECRET_IO_MESSAGE");
                    physical.WriteAllBytes(path, bytes);
                    if (calls == failedWrite && failAfterWrite) throw new IOException("SUPER_SECRET_IO_MESSAGE");
                },
                (source, destination) => { moves++; physical.MoveDirectory(source, destination); });
            var result = Invoke(NewArguments(target), fileSystem);
            Assert(result.Code == 3, "Injected I/O failure must return exit3.");
            Assert(calls == failedWrite && moves == 0, "Generation continued or published after write failure.");
            Assert(!(result.Output + result.Error).Contains("SUPER_SECRET_IO_MESSAGE", StringComparison.Ordinal), "Unexpected filesystem details leaked.");
            SameSnapshot(before, parent);
            Assert(Directory.EnumerateFileSystemEntries(parent).Count() == 1, "Owned staging directory survived write failure.");
        });
    }
}

Check("publication-collision-preserves-outsider-and-cleans-owned-stage", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    var physical = new PhysicalToolingFileSystem();
    var writes = 0;
    var moves = 0;
    string? staging = null;
    var fileSystem = new DelegatingFileSystem(
        (path, bytes) => { writes++; physical.WriteAllBytes(path, bytes); },
        (source, destination) =>
        {
            moves++;
            staging = source;
            Assert(Snapshot(source).Count == expectedFiles.Length, "Publication attempted before full template was written.");
            Directory.CreateDirectory(destination);
            File.WriteAllBytes(Path.Combine(destination, "outsider.bin"), [1, 255, 13, 10, 0]);
            physical.MoveDirectory(source, destination);
        });
    var result = Invoke(NewArguments(target), fileSystem);
    Assert(result.Code == 3 && writes == expectedFiles.Length && moves == 1);
    Assert(staging is not null && !Directory.Exists(staging), "Owned staging was retained after collision.");
    Assert(File.ReadAllBytes(Path.Combine(target, "outsider.bin")).SequenceEqual(new byte[] { 1, 255, 13, 10, 0 }), "Outsider target was damaged.");
    Assert(Directory.EnumerateFileSystemEntries(target).Count() == 1 && Directory.EnumerateFileSystemEntries(parent).Count() == 1,
        "Collision cleanup removed the outsider or retained generated files.");
});

Check("publication-io-failure-cleans-owned-stage-without-publishing", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    var physical = new PhysicalToolingFileSystem();
    var writes = 0;
    var fileSystem = new DelegatingFileSystem(
        (path, bytes) => { writes++; physical.WriteAllBytes(path, bytes); },
        (_, _) => throw new IOException("SUPER_SECRET_IO_MESSAGE"));
    var result = Invoke(NewArguments(target), fileSystem);
    Assert(result.Code == 3 && writes == expectedFiles.Length);
    Assert(!(result.Output + result.Error).Contains("SUPER_SECRET_IO_MESSAGE", StringComparison.Ordinal));
    AssertNoPublish(parent, target);
});

// Win32 ERROR_ACCESS_DENIED and ERROR_SHARING_VIOLATION as surfaced by Directory.Move
// when another process briefly holds a file inside the staging directory open. Only
// Windows retries them; elsewhere the same HRESULT is a real EACCES/EPERM.
const string FixedPathIo = """{"success":false,"code":"path.io","message":"The source, configuration or output path could not be safely read or written."}""";
foreach (var (label, hresult) in new[] { ("access-denied", unchecked((int)0x80070005)), ("sharing-violation", unchecked((int)0x80070020)) })
{
    Check("transient-publication-" + label + "-is-retried-on-windows-only", () =>
    {
        var parent = Scope();
        var target = Path.Combine(parent, "output");
        var physical = new PhysicalToolingFileSystem();
        var moves = 0;
        var fileSystem = new DelegatingFileSystem(physical.WriteAllBytes, (source, destination) =>
        {
            if (++moves <= 2) throw new IOException("SUPER_SECRET_IO_MESSAGE", hresult);
            physical.MoveDirectory(source, destination);
        });
        var result = Invoke(NewArguments(target), fileSystem);
        Assert(!(result.Output + result.Error).Contains("SUPER_SECRET_IO_MESSAGE", StringComparison.Ordinal));
        if (OperatingSystem.IsWindows())
        {
            Assert(result.Code == 0 && result.Error.Length == 0, "Transient publication denial was not retried: " + result.Error);
            Assert(moves == 3, "Expected two denied attempts and one successful publication; got " + moves);
            Assert(Directory.EnumerateFiles(target).Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(expectedFiles),
                "Retried publication did not produce the exact scaffold.");
            Assert(Directory.EnumerateFileSystemEntries(parent).SequenceEqual([target]), "Retried publication left staging residue.");
        }
        else
        {
            Assert(moves == 1, "Non-Windows publication denials must not be retried; got " + moves);
            Assert(result.Code == 3 && result.Output.Length == 0 && result.Error == FixedPathIo + Environment.NewLine,
                "Expected the fixed path.io stderr line without exception details.");
            AssertNoPublish(parent, target);
        }
    });
}

Check("persistent-publication-denial-is-bounded-and-cleans-owned-stage", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    var physical = new PhysicalToolingFileSystem();
    var moves = 0;
    var fileSystem = new DelegatingFileSystem(physical.WriteAllBytes, (_, _) =>
    {
        moves++;
        throw new IOException("SUPER_SECRET_IO_MESSAGE", unchecked((int)0x80070005));
    });
    var result = Invoke(NewArguments(target), fileSystem);
    var expectedMoves = OperatingSystem.IsWindows() ? CliApplication.PublishAttempts : 1;
    Assert(CliApplication.PublishAttempts > 1 && moves == expectedMoves,
        $"Expected {expectedMoves} bounded publication attempts; got {moves}.");
    Assert(result.Code == 3 && result.Output.Length == 0);
    Assert(result.Error == FixedPathIo + Environment.NewLine, "Expected the fixed path.io stderr line without exception details.");
    AssertNoPublish(parent, target);
});

Check("publication-retry-rechecks-destination-before-each-attempt", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    var physical = new PhysicalToolingFileSystem();
    var moves = 0;
    var fileSystem = new DelegatingFileSystem(physical.WriteAllBytes, (_, destination) =>
    {
        moves++;
        Directory.CreateDirectory(destination);
        File.WriteAllBytes(Path.Combine(destination, "outsider.bin"), [7, 255, 13, 10, 0]);
        throw new IOException("SUPER_SECRET_IO_MESSAGE", unchecked((int)0x80070005));
    });
    var result = Invoke(NewArguments(target), fileSystem);
    Assert(moves == 1, "A destination created between attempts must stop the retry; got " + moves);
    Assert(result.Code == 3 && result.Output.Length == 0);
    using var error = JsonDocument.Parse(result.Error);
    // Windows re-checks and reports the new destination; elsewhere the denial is not retried.
    var expectedCode = OperatingSystem.IsWindows() ? "path.exists" : "path.io";
    Assert(error.RootElement.GetProperty("code").GetString() == expectedCode, "Expected " + expectedCode + " after a denied attempt created the destination.");
    Assert(!result.Error.Contains("SUPER_SECRET_IO_MESSAGE", StringComparison.Ordinal));
    Assert(Directory.EnumerateFileSystemEntries(parent).SequenceEqual([target]), "Owned staging was retained after the collision.");
    Assert(Directory.EnumerateFileSystemEntries(target).Count() == 1
        && File.ReadAllBytes(Path.Combine(target, "outsider.bin")).SequenceEqual(new byte[] { 7, 255, 13, 10, 0 }), "Outsider target was damaged.");
});

Check("unexpected-staging-entry-retains-stage-and-outsider-bytes", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    var physical = new PhysicalToolingFileSystem();
    string? stage = null;
    string? producedFile = null;
    byte[]? producedBytes = null;
    var fileSystem = new DelegatingFileSystem(
        (path, bytes) =>
        {
            physical.WriteAllBytes(path, bytes);
            stage = Path.GetDirectoryName(path)!;
            producedFile = path;
            producedBytes = bytes;
            File.WriteAllBytes(Path.Combine(stage, "outsider.bin"), [0, 255, 13, 10, 9]);
            throw new IOException("SUPER_SECRET_IO_MESSAGE");
        },
        (_, _) => throw new InvalidOperationException("Publication must not run after write failure."));
    var result = Invoke(NewArguments(target), fileSystem);
    Assert(result.Code == 3 && stage is not null && Directory.Exists(stage));
    Assert(!Directory.Exists(target));
    Assert(File.ReadAllBytes(Path.Combine(stage!, "outsider.bin")).SequenceEqual(new byte[] { 0, 255, 13, 10, 9 }));
    Assert(File.ReadAllBytes(producedFile!).SequenceEqual(producedBytes!), "Unsafe cleanup partially deleted known files before discovering outsider.");
    Assert(Directory.EnumerateFileSystemEntries(stage!).Count() == 2 && Directory.EnumerateFileSystemEntries(parent).Count() == 1);
    Assert(!(result.Output + result.Error).Contains("SUPER_SECRET_IO_MESSAGE", StringComparison.Ordinal));
    using var error = JsonDocument.Parse(result.Error);
    Assert(error.RootElement.GetProperty("code").GetString() == "path.cleanup", "Unsafe cleanup must be distinct from successful rollback.");
});

Check("preexisting-directory-and-sentinel-remain-unchanged", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    Directory.CreateDirectory(target);
    File.WriteAllBytes(Path.Combine(target, "sentinel.bin"), [0, 255, 10, 13, 1]);
    var before = Snapshot(parent);
    var result = Run(NewArguments(target));
    Assert(result.Code == 3);
    SameSnapshot(before, parent);
    Assert(Directory.EnumerateDirectories(parent).Count() == 1);
});

Check("preexisting-empty-directory-is-not-adopted", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    Directory.CreateDirectory(target);
    Assert(Run(NewArguments(target)).Code == 3);
    Assert(Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any());
    Assert(Directory.EnumerateFileSystemEntries(parent).Count() == 1);
});

Check("preexisting-file-is-not-overwritten", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    File.WriteAllText(target, "ORIGINAL\r\nBYTES", new UTF8Encoding(false));
    var before = Snapshot(parent);
    Assert(Run(NewArguments(target)).Code == 3);
    SameSnapshot(before, parent);
});

Check("missing-parent-is-not-created", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "absent", "output");
    Assert(Run(NewArguments(target)).Code == 3);
    AssertNoPublish(parent, target);
});

Check("missing-engine-root-is-not-created", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    Assert(Run(NewArguments(target, root: Path.Combine(parent, "absent-engine"))).Code == 3);
    AssertNoPublish(parent, target);
});

Check("engine-root-file-is-not-a-project-root", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    var file = Path.Combine(parent, "engine-file");
    File.WriteAllText(file, "sentinel");
    var before = Snapshot(parent);
    Assert(Run(NewArguments(target, root: file)).Code == 3);
    SameSnapshot(before, parent);
});

Check("empty-engine-directory-is-not-accepted", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    var empty = Path.Combine(parent, "empty-engine");
    Directory.CreateDirectory(empty);
    Assert(Run(NewArguments(target, root: empty)).Code == 3);
    Assert(!Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(empty).Any());
    Assert(Directory.EnumerateFileSystemEntries(parent).Count() == 1);
});

Check("new-output-under-engine-src-rejected-without-any-sibling-change", () =>
{
    var parent = Path.Combine(engineRoot, "src");
    var before = Directory.EnumerateFileSystemEntries(parent).Order(StringComparer.Ordinal).ToArray();
    var target = Path.Combine(parent, "ToolingShouldNeverCreate" + Guid.NewGuid().ToString("N"));
    var result = Run(NewArguments(target));
    Assert(result.Code == 3, "An unignored checkout subtree must not be scaffold output.");
    Assert(!Directory.Exists(target) && !File.Exists(target));
    Assert(before.SequenceEqual(Directory.EnumerateFileSystemEntries(parent).Order(StringComparer.Ordinal)), "Rejected output altered the checkout subtree.");
});

Check("new-output-under-own-existing-local-parent-is-allowed", () =>
{
    var parent = Path.Combine(engineRoot, ".local", "tooling-contracts-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(parent);
    var target = Path.Combine(parent, "output");
    var result = Run(NewArguments(target));
    Assert(result.Code == 0, "Ignored .local output should be allowed: " + result.Error);
    Assert(Snapshot(target).Count == expectedFiles.Length);
});

Check("same-named-runner-wrapper-is-not-a-checkout-boundary", () =>
{
    var wrapper = Path.Combine(Scope(), "Cehpalon-Engine");
    Directory.CreateDirectory(wrapper);
    var source = CreateSourceFixture(wrapper);
    var parent = Path.Combine(source, ".local");
    Directory.CreateDirectory(parent);
    var target = Path.Combine(parent, "consumer");
    var result = Run(NewArguments(target, root: source));
    Assert(result.Code == 0, "A same-named wrapper without .git must not hide the actual checkout's .local: " + result.Error);
    Assert(Snapshot(target).Count == expectedFiles.Length);
    Assert(!Directory.Exists(Path.Combine(wrapper, ".git")), "The wrapper must remain an ordinary parent directory.");
});

foreach (var checkoutName in new[] { "Cehpalon-Engine", "Cehpalon-Engine-Docs", "Cehpalon-Engine-Samples" })
{
    Check("canonical-checkout-unignored-descendant-is-not-output-" + checkoutName, () =>
    {
        var programRoot = Scope();
        var source = CreateSourceFixture(programRoot);
        var parent = Path.Combine(programRoot, checkoutName);
        var before = Directory.EnumerateFileSystemEntries(parent).Order(StringComparer.Ordinal).ToArray();
        var target = Path.Combine(parent, "ToolingShouldNeverCreate" + Guid.NewGuid().ToString("N"));
        Assert(Run(NewArguments(target, root: source)).Code == 3);
        Assert(!Directory.Exists(target) && !File.Exists(target));
        Assert(before.SequenceEqual(Directory.EnumerateFileSystemEntries(parent).Order(StringComparer.Ordinal)), "Rejected output altered a sibling checkout.");
    });
}

foreach (var invalidSource in new (string Name, string Path, string Text)[]
{
    ("malformed-sdk-json", "global.json", "{ broken SUPER_SECRET_SOURCE_VALUE"),
    ("scalar-sdk-policy", "global.json", "{\"sdk\":\"SUPER_SECRET_SOURCE_VALUE\"}"),
    ("nonobject-sdk-root", "global.json", "[\"SUPER_SECRET_SOURCE_VALUE\"]"),
    ("numeric-sdk-version", "global.json", "{\"sdk\":{\"version\":123,\"rollForward\":\"disable\",\"allowPrerelease\":false}}"),
    ("wrong-sdk-version", "global.json", "{\"sdk\":{\"version\":\"SUPER_SECRET_SOURCE_VALUE\",\"rollForward\":\"disable\",\"allowPrerelease\":false}}"),
    ("release-candidate-sdk", "global.json", "{\"sdk\":{\"version\":\"11.0.100-rc.3.26522.148\",\"rollForward\":\"disable\",\"allowPrerelease\":false}}"),
    ("ga-sdk-prerelease-enabled", "global.json", "{\"sdk\":{\"version\":\"11.0.100\",\"rollForward\":\"disable\",\"allowPrerelease\":true}}"),
    ("ga-sdk-prerelease-unspecified", "global.json", "{\"sdk\":{\"version\":\"11.0.100\",\"rollForward\":\"disable\"}}"),
    ("ga-sdk-roll-forward-enabled", "global.json", "{\"sdk\":{\"version\":\"11.0.100\",\"rollForward\":\"latestPatch\",\"allowPrerelease\":false}}"),
    ("malformed-package-xml", "NuGet.Config", "<configuration>SUPER_SECRET_SOURCE_VALUE"),
    ("unapproved-package-feed", "NuGet.Config", "<configuration><packageSources><clear/><add key=\"secret\" value=\"https://SUPER_SECRET_SOURCE_VALUE.invalid/feed\" protocolVersion=\"3\"/></packageSources></configuration>")
})
{
    Check("invalid-source-" + invalidSource.Name + "-redacted-and-before-output", () =>
    {
        var parent = Scope();
        var source = CreateSourceFixture(parent);
        File.WriteAllText(Path.Combine(source, invalidSource.Path), invalidSource.Text, new UTF8Encoding(false));
        var before = Snapshot(parent);
        var target = Path.Combine(parent, "output");
        var result = Run(NewArguments(target, root: source));
        Assert(result.Code == 3, "Invalid source policy must be structured path/source exit3.");
        Assert(!(result.Output + result.Error).Contains("SUPER_SECRET_SOURCE_VALUE", StringComparison.Ordinal));
        using var error = JsonDocument.Parse(result.Error);
        Assert(error.RootElement.GetProperty("success").ValueKind == JsonValueKind.False);
        Assert(!Directory.Exists(target));
        SameSnapshot(before, parent);
        Assert(Directory.EnumerateDirectories(parent).Count() == 3, "Invalid source created staging/output.");
    });
}

Check("scaffold-enforces-per-file-source-byte-limit", () =>
{
    const int byteLimit = 4 * 1024 * 1024;
    const string relativePath = "src/Cehpalon.Engine.Core/Contracts.cs";
    var source = CreateSourceFixture(Scope());
    var input = Path.Combine(source, relativePath.Replace('/', Path.DirectorySeparatorChar));
    using (var file = File.Open(input, FileMode.Append))
    {
        // Keep the copied C# valid, and make the UTF-8 byte count differ from the character count.
        file.Write("\n// source-size-boundary-fixture é "u8);
        var padding = new byte[checked((int)(byteLimit - file.Length - 1))];
        padding.AsSpan().Fill((byte)' ');
        file.Write(padding);
        file.WriteByte((byte)'\n');
    }
    Assert(new FileInfo(input).Length == byteLimit, "Expected a source fixture of exactly 4 MiB.");

    var acceptedTarget = Path.Combine(Scope(), "consumer");
    var accepted = Run(NewArguments(acceptedTarget, root: source));
    Assert(accepted.Code == 0 && accepted.Error.Length == 0, "Expected successful scaffolding at exactly 4 MiB; got exit " + accepted.Code);
    Assert(Snapshot(acceptedTarget).Keys.Order(StringComparer.Ordinal).SequenceEqual(expectedFiles.Order(StringComparer.Ordinal)),
        "Expected the complete scaffold at the byte limit.");
    using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(acceptedTarget, "engine-source.json")));
    var observed = manifest.RootElement.GetProperty("inputs").EnumerateArray().Single(item => item.GetProperty("path").GetString() == relativePath);
    Assert(observed.GetProperty("bytes").GetInt64() == byteLimit, "The scaffold must record the full source input size.");

    using (var file = File.Open(input, FileMode.Append))
        file.WriteByte((byte)' ');
    Assert(new FileInfo(input).Length == byteLimit + 1, "Expected the same source fixture one byte over 4 MiB.");

    var rejectedParent = Scope();
    var rejectedTarget = Path.Combine(rejectedParent, "consumer");
    var rejected = Run(NewArguments(rejectedTarget, root: source));
    Assert(rejected.Code == 3 && rejected.Output.Length == 0, "Expected exit 3 with empty stdout one byte over the limit.");
    Assert(rejected.Error == """{"success":false,"code":"source.size","message":"An Engine source input exceeds the supported limit."}""" + Environment.NewLine,
        "Expected the fixed source.size stderr line without paths or source text.");
    AssertNoPublish(rejectedParent, rejectedTarget);
});

foreach (var metacharacter in new[] { ";", "%", "$", "@" })
{
    Check("msbuild-metacharacter-in-source-path-rejected-" + metacharacter, () =>
    {
        var parent = Scope();
        var fixtureParent = Path.Combine(parent, "source" + metacharacter + "path");
        Directory.CreateDirectory(fixtureParent);
        var source = CreateSourceFixture(fixtureParent);
        var before = Snapshot(parent);
        var target = Path.Combine(parent, "output");
        var result = Run(NewArguments(target, root: source));
        Assert(result.Code == 3, "Source path with MSBuild syntax must be rejected before output.");
        SameSnapshot(before, parent);
        Assert(!Directory.Exists(target) && Directory.EnumerateFileSystemEntries(parent).Count() == 1);
    });
}

foreach (var pathNamespace in new[] { @"\\?\C:\NoIO", @"\\.\NUL" })
{
    foreach (var argument in new[] { "output", "engine-root", "config" })
    {
        Check("device-namespace-rejected-before-io-" + argument + "-" + pathNamespace, () =>
        {
            var parent = Scope();
            var target = Path.Combine(parent, "output");
            var arguments = argument switch
            {
                "output" => NewArguments(pathNamespace),
                "engine-root" => NewArguments(target, root: pathNamespace),
                _ => new[] { "validate", "--config", pathNamespace }
            };
            var result = Run(arguments);
            Assert(result.Code == 3);
            using var error = JsonDocument.Parse(result.Error);
            Assert(error.RootElement.GetProperty("code").GetString() == "path.namespace", "Device path must be rejected lexically before filesystem access.");
            AssertNoPublish(parent, target);
        });
    }
}

if (OperatingSystem.IsWindows())
{
    Check("windows-extended-output-path-cannot-bypass-checkout-boundary", () =>
    {
        var parent = Scope();
        var source = CreateSourceFixture(parent);
        var target = Path.Combine(source, "src", "UnexpectedOutput");
        var before = Snapshot(parent);
        Assert(Run(NewArguments(@"\\?\" + target, root: source)).Code == 3);
        Assert(!Directory.Exists(target));
        SameSnapshot(before, parent);
        Assert(!Directory.EnumerateDirectories(Path.Combine(source, "src")).Any(path => Path.GetFileName(path).StartsWith(".cehpalon-stage-", StringComparison.Ordinal)));
    });
    Check("windows-extended-source-path-is-rejected-before-output", () =>
    {
        var parent = Scope();
        var source = CreateSourceFixture(parent);
        var before = Snapshot(parent);
        var target = Path.Combine(parent, "output");
        Assert(Run(NewArguments(target, root: @"\\?\" + source)).Code == 3);
        Assert(!Directory.Exists(target));
        SameSnapshot(before, parent);
        Assert(Directory.EnumerateDirectories(parent).Count() == 3);
    });
    Check("windows-extended-config-path-is-rejected-without-modification", () =>
    {
        var parent = Scope();
        var target = Path.Combine(parent, "output");
        Assert(Run(NewArguments(target)).Code == 0);
        var before = Snapshot(parent);
        Assert(Run("validate", "--config", @"\\?\" + Path.Combine(target, "appsettings.json")).Code == 3);
        SameSnapshot(before, parent);
    });
}

Check("existing-directory-symlink-is-not-followed-or-removed", () =>
{
    var parent = Scope();
    var external = Path.Combine(parent, "external");
    var target = Path.Combine(parent, "output");
    Directory.CreateDirectory(external);
    File.WriteAllText(Path.Combine(external, "sentinel"), "outside-content");
    Directory.CreateSymbolicLink(target, external);
    var before = Snapshot(external);
    Assert(Run(NewArguments(target)).Code == 3);
    Assert(new DirectoryInfo(target).LinkTarget is not null, "Existing symlink was removed or replaced.");
    SameSnapshot(before, external);
    Assert(Directory.EnumerateFileSystemEntries(parent).Count() == 2);
});

Check("dangling-directory-symlink-is-not-replaced", () =>
{
    var parent = Scope();
    var missing = Path.Combine(parent, "not-created");
    var target = Path.Combine(parent, "output");
    Directory.CreateSymbolicLink(target, missing);
    Assert(Run(NewArguments(target)).Code == 3);
    Assert(new DirectoryInfo(target).LinkTarget is not null, "Dangling symlink was removed or replaced.");
    Assert(!Directory.Exists(missing));
    Assert(Directory.EnumerateFileSystemEntries(parent).Count() == 1);
});

Check("output-parent-symlink-is-not-followed", () =>
{
    var parent = Scope();
    var external = Path.Combine(parent, "external");
    var link = Path.Combine(parent, "linked-parent");
    Directory.CreateDirectory(external);
    File.WriteAllBytes(Path.Combine(external, "sentinel"), [0, 255, 13, 10]);
    Directory.CreateSymbolicLink(link, external);
    var before = Snapshot(external);
    Assert(Run(NewArguments(Path.Combine(link, "output"))).Code == 3);
    Assert(new DirectoryInfo(link).LinkTarget is not null);
    SameSnapshot(before, external);
    Assert(Directory.EnumerateFileSystemEntries(parent).Count() == 2);
});

Check("source-input-symlink-is-not-followed", () =>
{
    var parent = Scope();
    var source = CreateSourceFixture(parent);
    var realInput = Path.Combine(parent, "external-global.json");
    File.Copy(Path.Combine(source, "global.json"), realInput);
    File.Delete(Path.Combine(source, "global.json"));
    File.CreateSymbolicLink(Path.Combine(source, "global.json"), realInput);
    var before = File.ReadAllBytes(realInput);
    var target = Path.Combine(parent, "output");
    Assert(Run(NewArguments(target, root: source)).Code == 3);
    Assert(new FileInfo(Path.Combine(source, "global.json")).LinkTarget is not null);
    Assert(File.ReadAllBytes(realInput).SequenceEqual(before));
    Assert(!Directory.Exists(target) && Directory.EnumerateDirectories(parent).Count() == 3);
});

Check("valid-generated-config-validates-without-changing-files", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    Assert(Run(NewArguments(target)).Code == 0);
    var before = Snapshot(parent);
    var config = Path.Combine(target, "appsettings.json");
    var result = Run("validate", "--config", config);
    AssertConfigByteSuccess(result, "portable-request-reply");
    var explicitProfile = Run("validate", "--config", config, "--profile", "portable-request-reply");
    Assert(explicitProfile.Code == 0 && explicitProfile.Error.Length == 0);
    Assert(result.Output == explicitProfile.Output, "Omitting --profile should yield the same result as the explicit portable profile.");
    SameSnapshot(before, parent);
});

Check("portable-validate-plans-without-invoking-selected-factories", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "consumer");
    var scaffold = Run([.. NewArguments(target), "--profile", "portable-request-reply"]);
    Assert(scaffold.Code == 0 && scaffold.Error.Length == 0, "Portable scaffold failed: " + scaffold.Error);
    var off = Path.Combine(target, "appsettings.off.json");

    string[] Entries() => Directory.EnumerateFileSystemEntries(parent, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).ToArray();

    void ValidatePlan(string configPath, bool optionalEnabled, string[] order)
    {
        var files = Snapshot(parent);
        var entries = Entries();
        var result = Run("validate", "--profile", "portable-request-reply", "--config", configPath);
        SameSnapshot(files, parent);
        Assert(Entries().SequenceEqual(entries), "Validation left unexpected filesystem entries.");

        AssertConfigByteSuccess(result, "portable-request-reply");
        using var json = JsonDocument.Parse(result.Output);
        var plan = json.RootElement;
        Assert(plan.GetProperty("activationOrder").EnumerateArray().Select(module => module.GetString()).SequenceEqual(order),
            "Expected activation order [" + string.Join(", ", order) + "].");
        var modules = plan.GetProperty("modules").EnumerateArray().ToDictionary(module => module.GetProperty("id").GetString()!);

        void AssertDecision(string id, bool enabled, string reason)
        {
            var decision = modules[id];
            Assert(decision.GetProperty("isEnabled").GetBoolean() == enabled && decision.GetProperty("reason").GetString() == reason,
                $"Expected {id} decision with isEnabled={enabled} and reason '{reason}'.");
        }

        AssertDecision("app", false, "explicit Enabled:false");
        AssertDecision("optional", optionalEnabled, optionalEnabled ? "explicit Enabled:true" : "explicit Enabled:false");
        AssertDecision("core", optionalEnabled, optionalEnabled ? "support dependency of optional" : "not selected or required");
    }

    var previousDirectory = Directory.GetCurrentDirectory();
    try
    {
        Directory.SetCurrentDirectory(parent);
        ValidatePlan(off, optionalEnabled: false, order: []);

        // The generated consumer's optional factory throws if activated. Select it only for planning.
        var config = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(off))!;
        config["Cehpalon"]!["Modules"]!["optional"]!["Enabled"] = true;
        var optional = Path.Combine(target, "appsettings.optional.json");
        File.WriteAllText(optional, config.ToJsonString());
        ValidatePlan(optional, optionalEnabled: true, order: ["core", "optional"]);
    }
    finally
    {
        Directory.SetCurrentDirectory(previousDirectory);
    }
});

foreach (var setting in new (string Name, string From, string To)[]
{
    ("unsupported-topology", "SingleProcess", "Distributed"),
    ("unsupported-pattern", "RequestReply", "EventSourcing"),
    ("unsupported-architecture", "Modular", "Microservices")
})
{
    Check("generated-config-rejects-" + setting.Name + "-without-mutation", () =>
    {
        var parent = Scope();
        var target = Path.Combine(parent, "output");
        Assert(Run(NewArguments(target)).Code == 0);
        var path = Path.Combine(target, "appsettings.json");
        var original = File.ReadAllText(path);
        Assert(original.Contains(setting.From, StringComparison.Ordinal), "Expected baseline config setting not present.");
        File.WriteAllText(path, original.Replace(setting.From, setting.To, StringComparison.Ordinal), new UTF8Encoding(false));
        var before = Snapshot(parent);
        var result = Run("validate", "--config", path);
        AssertDiagnostic(result, "config.invalid", setting.To, "CFG_PROFILE");
        SameSnapshot(before, parent);
    });
}

foreach (var profile in new[] { "portable-request-reply", "small-api" })
foreach (var setting in new (string Field, string Supported)[]
{
    ("Architecture", "Modular"),
    ("Topology", "SingleProcess"),
    ("Pattern", "RequestReply")
})
{
    Check($"{profile}-unsupported-{setting.Field}-suggests-supported-value", () =>
    {
        var parent = Scope();
        var target = Path.Combine(parent, "consumer");
        Assert(Run([.. NewArguments(target), "--profile", profile]).Code == 0);
        var path = Path.Combine(target, "appsettings.json");
        var config = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        const string rejectedValue = "rejected-tuple-value-fixture";
        config["Cehpalon"]![setting.Field] = rejectedValue;
        File.WriteAllText(path, config.ToJsonString());
        var before = Snapshot(parent);
        var result = Run("validate", "--profile", profile, "--config", path);
        AssertDiagnostic(result, "config.invalid", rejectedValue, "CFG_PROFILE");
        using var error = JsonDocument.Parse(result.Error);
        var diagnostic = error.RootElement.GetProperty("diagnostics").EnumerateArray().Single();
        Assert(diagnostic.TryGetProperty("hint", out var hint)
            && hint.GetString() == $"$.Cehpalon.{setting.Field}: Only {setting.Supported} is supported in schema 1.",
            "Expected a hint naming the rejected setting and its supported value.");
        Assert(result.Error == $$"""{"success":false,"code":"config.invalid","message":"Configuration was rejected before activation.","diagnostics":[{"code":"CFG_PROFILE","path":"$.Cehpalon","message":"Configuration violates the selected profile.","hint":"$.Cehpalon.{{setting.Field}}: Only {{setting.Supported}} is supported in schema 1."}]}""" + Environment.NewLine,
            "Profile tuple rejection stderr changed.");
        SameSnapshot(before, parent);
    });
}

Check("mixed-config-diagnostics-hint-only-for-profile-and-redact-input", () =>
{
    var parent = Scope();
    var path = Path.Combine(parent, "config.json");
    const string rejectedVersion = "947631";
    const string rejectedArchitecture = "rejected-architecture-fixture";
    const string rejectedPattern = "rejected-pattern-fixture";
    const string rejectedModules = "rejected-modules-fixture";
    File.WriteAllText(path, $$"""
        {
          "Cehpalon": {
            "SchemaVersion": {{rejectedVersion}},
            "Architecture": "{{rejectedArchitecture}}",
            "Topology": "SingleProcess",
            "Pattern": "{{rejectedPattern}}",
            "Modules": "{{rejectedModules}}"
          }
        }
        """);
    var before = Snapshot(parent);
    var result = Run("validate", "--config", path);
    AssertDiagnostic(result, "config.invalid", nestedCode: "CFG_PROFILE");
    foreach (var rejected in new[] { rejectedVersion, rejectedArchitecture, rejectedPattern, rejectedModules })
        Assert(!result.Error.Contains(rejected, StringComparison.Ordinal), "Stderr echoed rejected configuration input.");

    using var error = JsonDocument.Parse(result.Error);
    var diagnostics = error.RootElement.GetProperty("diagnostics").EnumerateArray().ToArray();
    Assert(diagnostics.Select(diagnostic => diagnostic.GetProperty("code").GetString()).Order(StringComparer.Ordinal)
        .SequenceEqual(["CFG_MODULES", "CFG_PROFILE", "CFG_PROFILE", "CFG_VERSION"]), "Expected both profile and non-profile rejections.");
    var profileHints = new List<string?>();
    foreach (var diagnostic in diagnostics)
    {
        var code = diagnostic.GetProperty("code").GetString();
        var hasHint = diagnostic.TryGetProperty("hint", out var hint);
        Assert(hasHint == (code == "CFG_PROFILE"), $"Unexpected hint presence for {code}.");
        if (hasHint) profileHints.Add(hint.GetString());
    }
    Assert(profileHints.Order(StringComparer.Ordinal).SequenceEqual([
        "$.Cehpalon.Architecture: Only Modular is supported in schema 1.",
        "$.Cehpalon.Pattern: Only RequestReply is supported in schema 1."]), "Expected one fixed hint for each rejected tuple field.");
    SameSnapshot(before, parent);
});

Check("unknown-module-config-diagnostic-does-not-disclose-module-key", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "output");
    Assert(Run(NewArguments(target)).Code == 0);
    var path = Path.Combine(target, "appsettings.json");
    var text = File.ReadAllText(path);
    Assert(text.Contains("\"app\"", StringComparison.Ordinal));
    File.WriteAllText(path, text.Replace("\"app\"", "\"SUPER_SECRET_CONFIG_VALUE\"", StringComparison.Ordinal), new UTF8Encoding(false));
    var before = Snapshot(parent);
    var result = Run("validate", "--config", path);
    Assert(result.Code == 2);
    Assert(!(result.Output + result.Error).Contains("SUPER_SECRET_CONFIG_VALUE", StringComparison.Ordinal), "Unknown module key leaked in diagnostic code/path/message.");
    using var error = JsonDocument.Parse(result.Error);
    var diagnostic = error.RootElement.GetProperty("diagnostics").EnumerateArray().Single();
    Assert(diagnostic.GetProperty("code").GetString() == "CFG_UNKNOWN_MODULE" && !diagnostic.TryGetProperty("hint", out _),
        "Only unsupported profile tuple diagnostics may include a hint.");
    Assert(result.Error == """{"success":false,"code":"config.invalid","message":"Configuration was rejected before activation.","diagnostics":[{"code":"CFG_UNKNOWN_MODULE","path":"$.Cehpalon","message":"Configuration violates the selected profile."}]}""" + Environment.NewLine,
        "Portable unknown-module rejection stderr changed.");
    SameSnapshot(before, parent);
});

Check("missing-config-has-path-exit-without-creation", () =>
{
    var parent = Scope();
    var path = Path.Combine(parent, "missing.json");
    Assert(Run("validate", "--config", path).Code == 3);
    Assert(!Directory.EnumerateFileSystemEntries(parent).Any());
});

Check("directory-config-is-rejected-without-mutation", () =>
{
    var parent = Scope();
    Assert(Run("validate", "--config", parent).Code == 3);
    Assert(!Directory.EnumerateFileSystemEntries(parent).Any());
});

const string redactedConfigMessage = "Configuration violates the selected profile.";
const string sectionConfigMessage = "Add the required top-level section 'Cehpalon' using this exact casing.";
foreach (var invalid in new (string Name, string Text, string Code, string Message)[]
{
    ("empty", "", "CFG_JSON", redactedConfigMessage),
    ("malformed", "{ not-json SUPER_SECRET_CONFIG_VALUE", "CFG_JSON", redactedConfigMessage),
    ("no-engine-section", """{"ConnectionStrings":{"Secret":"SUPER_SECRET_CONFIG_VALUE"}}""", "CFG_SECTION", sectionConfigMessage),
    ("wrong-case-engine-section", """{"cehpalon":{"Secret":"SUPER_SECRET_CONFIG_VALUE"}}""", "CFG_SECTION", sectionConfigMessage),
    ("scalar-root", "\"SUPER_SECRET_CONFIG_VALUE\"", "CFG_ROOT", redactedConfigMessage),
    ("array-root", """["SUPER_SECRET_CONFIG_VALUE"]""", "CFG_ROOT", redactedConfigMessage),
    ("duplicate-engine-sections", """{"Cehpalon":{},"Cehpalon":{"secret":"SUPER_SECRET_CONFIG_VALUE"}}""", "CFG_DUPLICATE", redactedConfigMessage)
})
{
    foreach (var profile in new[] { null, "portable-request-reply", "small-api" })
    {
        Check($"invalid-config-{invalid.Name}-{profile ?? "default"}-preserves-bytes-and-redacts-content", () =>
        {
            var result = ValidateConfigByteFixture(Encoding.UTF8.GetBytes(invalid.Text), profile);
            Assert(result.Code == 2 && result.Output.Length == 0, "Invalid configuration must exit 2 with empty stdout.");
            var expected = $$"""{"success":false,"code":"config.invalid","message":"Configuration was rejected before activation.","diagnostics":[{"code":"{{invalid.Code}}","path":"$.Cehpalon","message":{{JsonSerializer.Serialize(invalid.Message)}}}]}""";
            Assert(result.Error == expected + Environment.NewLine, "Expected one exact, redacted configuration diagnostic on stderr.");
        });
    }
}

Check("oversize-config-rejected-without-content-disclosure", () =>
{
    var parent = Scope();
    var path = Path.Combine(parent, "large.json");
    File.WriteAllText(path, "{\"Secret\":\"SUPER_SECRET_CONFIG_VALUE" + new string('x', 1024 * 1024) + "\"}", new UTF8Encoding(false));
    var before = Snapshot(parent);
    var result = Run("validate", "--config", path);
    Assert(result.Code == 2);
    Assert(!(result.Output + result.Error).Contains("SUPER_SECRET_CONFIG_VALUE", StringComparison.Ordinal));
    SameSnapshot(before, parent);
});

const string configByteFixturePath = "config-byte-path-fixture.json";
const string configByteFixtureValue = "config-byte-data-fixture";
const string portableConfigByteModules = "\"app\": { \"Enabled\": true }";
const string smallApiConfigByteModules = "\"host\": { \"Enabled\": true }, \"api\": { \"Enabled\": true }";

byte[] ConfigByteFixture(bool bom = false, int? length = null, string modules = portableConfigByteModules)
{
    var json = Encoding.UTF8.GetBytes($$"""
        {
          "Unrelated": "{{configByteFixtureValue}}é",
          "Cehpalon": {
            "SchemaVersion": 1, "Architecture": "Modular", "Topology": "SingleProcess", "Pattern": "RequestReply",
            "Modules": { {{modules}} }
          }
        }
        """);
    byte[] bytes = bom ? [0xEF, 0xBB, 0xBF, .. json] : json;
    if (length is not int byteLength) return bytes;

    var padded = new byte[byteLength];
    bytes.CopyTo(padded, 0);
    padded.AsSpan(bytes.Length).Fill((byte)' '); // Trailing JSON whitespace, one byte per space.
    return padded;
}

byte[] MalformedConfigByteFixture(string modules = portableConfigByteModules)
{
    var bytes = ConfigByteFixture(modules: modules);
    var index = bytes.AsSpan().IndexOf("é"u8);
    Assert(index >= 0, "Expected a multibyte fixture value.");
    // Break the UTF-8 sequence in a string where replacement decoding would still leave valid JSON.
    bytes[index + 1] = (byte)'(';
    return bytes;
}

CliResult ValidateConfigByteFixture(byte[] bytes, string? profile = null)
{
    var parent = Scope();
    var path = Path.Combine(parent, configByteFixturePath);
    File.WriteAllBytes(path, bytes);
    Assert(new FileInfo(path).Length == bytes.Length, "Configuration fixture byte length did not match.");

    var result = profile is null
        ? Run("validate", "--config", path)
        : Run("validate", "--profile", profile, "--config", path);
    Assert(Directory.EnumerateFileSystemEntries(parent).SequenceEqual([path]) && File.ReadAllBytes(path).SequenceEqual(bytes),
        "Validation must leave only the unchanged input file.");
    return result;
}

void AssertConfigByteSuccess(CliResult result, string profile)
{
    Assert(result.Code == 0 && result.Error.Length == 0, "Expected successful validation with empty stderr.");
    Assert(result.Output.EndsWith(Environment.NewLine, StringComparison.Ordinal)
        && !result.Output[..^Environment.NewLine.Length].Contains('\n'), "Expected one JSON line on stdout.");
    using var json = JsonDocument.Parse(result.Output);
    Assert(json.RootElement.GetProperty("success").GetBoolean()
        && json.RootElement.GetProperty("status").GetString() == "passed"
        && json.RootElement.GetProperty("profile").GetString() == profile
        && json.RootElement.GetProperty("schemaVersion").GetInt32() == 1, $"Expected a successful {profile} validation result.");
}

void AssertConfigByteDiagnostic(CliResult result, string code, string message)
{
    AssertDiagnostic(result, code, configByteFixtureValue);
    Assert(!result.Error.Contains(configByteFixturePath, StringComparison.Ordinal), "Diagnostic echoed the configuration path.");
    var expected = $$"""{"success":false,"code":"{{code}}","message":"{{message}}"}""";
    Assert(result.Error == expected + Environment.NewLine, "Configuration byte rejection stderr changed.");
}

foreach (var fixture in new (string Name, int? Length)[]
{
    ("validate-accepts-utf8-bom", null),
    ("validate-accepts-exact-config-byte-limit-including-bom", CompositionCompiler.MaximumConfigurationBytes)
})
{
    Check(fixture.Name, () =>
    {
        var result = ValidateConfigByteFixture(ConfigByteFixture(bom: true, length: fixture.Length));
        AssertConfigByteSuccess(result, "portable-request-reply");
    });
}

Check("validate-rejects-one-byte-over-config-limit-including-bom", () =>
{
    // Without the three BOM bytes this same JSON payload would fit within the limit.
    var result = ValidateConfigByteFixture(ConfigByteFixture(bom: true, length: CompositionCompiler.MaximumConfigurationBytes + 1));
    AssertConfigByteDiagnostic(result, "config.size", "Configuration exceeds the supported UTF-8 byte limit.");
});

Check("invalid-utf8-config-is-rejected-without-modification", () =>
{
    var bytes = MalformedConfigByteFixture();
    AssertConfigByteDiagnostic(ValidateConfigByteFixture(bytes), "config.encoding", "Configuration must be valid UTF-8.");
});

Check("small-api-validate-accepts-exact-config-byte-limit-including-bom", () =>
{
    var bytes = ConfigByteFixture(bom: true, length: CompositionCompiler.MaximumConfigurationBytes, modules: smallApiConfigByteModules);
    AssertConfigByteSuccess(ValidateConfigByteFixture(bytes, "small-api"), "small-api");
});

Check("small-api-validate-rejects-one-byte-over-config-limit-including-bom", () =>
{
    var bytes = ConfigByteFixture(bom: true, length: CompositionCompiler.MaximumConfigurationBytes + 1, modules: smallApiConfigByteModules);
    AssertConfigByteDiagnostic(ValidateConfigByteFixture(bytes, "small-api"), "config.size", "Configuration exceeds the supported UTF-8 byte limit.");
});

Check("small-api-validate-rejects-malformed-utf8-without-modification", () =>
{
    var bytes = MalformedConfigByteFixture(smallApiConfigByteModules);
    // Prove a permissive decoder would leave a configuration that passes Small API validation.
    var replacementDecoded = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes));
    AssertConfigByteSuccess(ValidateConfigByteFixture(replacementDecoded, "small-api"), "small-api");
    AssertConfigByteDiagnostic(ValidateConfigByteFixture(bytes, "small-api"), "config.encoding", "Configuration must be valid UTF-8.");
});

Check("small-api-validate-reports-plan-with-explicitly-disabled-worker", () =>
{
    var bytes = ConfigByteFixture(modules: """
        "graphql": { "Enabled": true },
        "api": { "Enabled": true },
        "worker": { "Enabled": false }
        """);
    var result = ValidateConfigByteFixture(bytes, "small-api");
    Assert(result.Code == 0 && result.Error.Length == 0, "Expected Small API validation to exit 0 with empty stderr.");
    using var json = JsonDocument.Parse(result.Output);
    var plan = json.RootElement;
    Assert(plan.GetProperty("activationOrder").EnumerateArray().Select(module => module.GetString()).SequenceEqual(["host", "api", "graphql"]),
        "Expected only host, API and GraphQL in that activation order.");
    var worker = plan.GetProperty("modules").EnumerateArray().Single(module => module.GetProperty("id").GetString() == "worker");
    Assert(worker.GetProperty("isEnabled").ValueKind == JsonValueKind.False
        && worker.GetProperty("reason").GetString() == "explicit Enabled:false",
        "Expected the Worker decision to report explicit disablement.");
});

foreach (var transport in new[] { "grpc", "sse" })
{
    Check("small-api-explicitly-disabled-" + transport + "-does-not-select-host", () =>
    {
        var bytes = ConfigByteFixture(modules: $$"""
            "{{transport}}": { "Enabled": false }
            """);
        var result = ValidateConfigByteFixture(bytes, "small-api");
        AssertConfigByteSuccess(result, "small-api");
        using var json = JsonDocument.Parse(result.Output);
        var plan = json.RootElement;
        Assert(plan.GetProperty("activationOrder").GetArrayLength() == 0);
        var decision = plan.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("id").GetString() == transport);
        Assert(!decision.GetProperty("isEnabled").GetBoolean() && decision.GetProperty("reason").GetString() == "explicit Enabled:false");
    });
}

Check("small-api-validate-sparse-graphql-plan-requires-host", () =>
{
    const string graphqlOnly = "\"graphql\": { \"Enabled\": true }";
    var result = ValidateConfigByteFixture(ConfigByteFixture(modules: graphqlOnly), "small-api");
    AssertConfigByteSuccess(result, "small-api");
    using var json = JsonDocument.Parse(result.Output);
    var plan = json.RootElement;
    Assert(plan.GetProperty("activationOrder").EnumerateArray().Select(module => module.GetString()).SequenceEqual(["host", "graphql"]),
        "Expected the required host before GraphQL and no other module in the activation order.");
    var enabled = plan.GetProperty("modules").EnumerateArray()
        .Where(module => module.GetProperty("isEnabled").GetBoolean())
        .Select(module => module.GetProperty("id").GetString())
        .Order(StringComparer.Ordinal);
    Assert(enabled.SequenceEqual(["graphql", "host"]), "Expected only GraphQL and its required host to be enabled.");

    var hostDisabled = ConfigByteFixture(modules: $$"""
        {{graphqlOnly}}, "host": { "Enabled": false }
        """);
    AssertDiagnostic(ValidateConfigByteFixture(hostDisabled, "small-api"), "config.invalid", nestedCode: "PLAN_FORBIDDEN");
});

string[] SmallArguments(string target) => [.. NewArguments(target), "--profile", "small-api"];
string[] smallFiles = ["Catalog.cs", "CatalogJsonRpc.cs", "Consumer.csproj", "ContractExport.cs", "FixtureHost.cs", "JsonRpcSelfTest.cs", "NuGet.Config", "Program.cs", "README.md", "SelfTest.cs",
    "appsettings.graphql-only.json", "appsettings.graphql.json", "appsettings.json", "appsettings.off.json", "engine-source.json", "global.json"];

Check("small-api-release-candidate-jwt-policy-rejected-before-output", () =>
{
    var parent = Scope(); var source = CreateSourceFixture(parent);
    var policy = Path.Combine(source, "Directory.Packages.props");
    var text = File.ReadAllText(policy);
    Assert(text.Contains("[11.0.0]", StringComparison.Ordinal), "Fixture must start at the stable JWT pin.");
    File.WriteAllText(policy, text.Replace("[11.0.0]", "[11.0.0-rc.3.26522.148]", StringComparison.Ordinal), new UTF8Encoding(false));
    var before = Snapshot(parent); var target = Path.Combine(parent, "output");
    var result = Run([.. NewArguments(target, root: source), "--profile", "small-api"]);
    Assert(result.Code == 3 && !Directory.Exists(target));
    SameSnapshot(before, parent);
});

Check("small-api-rejects-outdated-cryptography-before-publication", () =>
{
    var source = CreateSourceFixture(Scope(), includeSmallApi: true);
    var policy = Path.Combine(source, "Directory.Packages.props");
    var document = XDocument.Load(policy, LoadOptions.PreserveWhitespace);
    var pin = document.Descendants("PackageVersion").Single(x => (string?)x.Attribute("Include") == "Microsoft.Bcl.Cryptography");
    Assert((string?)pin.Attribute("Version") == "[10.0.16]");
    pin.SetAttributeValue("Version", "[10.0.2]");
    File.WriteAllText(policy, document.ToString(SaveOptions.DisableFormatting), new UTF8Encoding(false));
    var parent = Scope();
    var target = Path.Combine(parent, "consumer");
    var result = Run([.. NewArguments(target, root: source), "--profile", "small-api"]);
    Assert(result.Code == 3 && result.Output.Length == 0);
    using var error = JsonDocument.Parse(result.Error);
    Assert(error.RootElement.GetProperty("code").GetString() == "source.packages", result.Error);
    AssertNoPublish(parent, target);
});

Check("scaffold-validates-package-pins-for-selected-profile", () =>
{
    var source = CreateSourceFixture(Scope(), includeSmallApi: true);
    var smallTarget = Path.Combine(Scope(), "consumer");
    var small = Run([.. NewArguments(smallTarget, root: source), "--profile", "small-api"]);
    Assert(small.Code == 0 && small.Error.Length == 0, "Unchanged Small API source fixture must scaffold successfully: " + small.Error);
    Assert(Snapshot(smallTarget).Keys.Order(StringComparer.Ordinal).SequenceEqual(smallFiles.Order(StringComparer.Ordinal)),
        "Expected a complete Small API scaffold from the unchanged fixture.");

    var hotChocolatePin = """<PackageVersion Include="HotChocolate.AspNetCore" Version="[16.7.1]" />"""u8;
    var policy = Path.Combine(source, "Directory.Packages.props");
    var original = File.ReadAllBytes(policy);
    var index = original.AsSpan().IndexOf(hotChocolatePin);
    Assert(index >= 0 && index == original.AsSpan().LastIndexOf(hotChocolatePin),
        "Expected one copy of the supported HotChocolate.AspNetCore pin in the fixture.");
    var end = index + hotChocolatePin.Length;
    byte[] modified = [.. original.AsSpan(0, end), .. hotChocolatePin, .. original.AsSpan(end)];
    File.WriteAllBytes(policy, modified);
    var modifiedHash = Convert.ToHexStringLower(SHA256.HashData(modified));

    var rejectedParent = Scope();
    var rejectedTarget = Path.Combine(rejectedParent, "consumer");
    var rejected = Run([.. NewArguments(rejectedTarget, root: source), "--profile", "small-api"]);
    Assert(rejected.Code == 3 && rejected.Output.Length == 0, "Duplicate Small API package pin must return exit 3 with empty stdout.");
    Assert(rejected.Error == """{"success":false,"code":"source.packages","message":"Engine package policy does not match the supported Small API profile."}""" + Environment.NewLine,
        "Expected one structured source.packages error on stderr.");
    AssertNoPublish(rejectedParent, rejectedTarget);

    var portableTarget = Path.Combine(Scope(), "consumer");
    var portable = Run([.. NewArguments(portableTarget, root: source), "--profile", "portable-request-reply"]);
    Assert(portable.Code == 0 && portable.Error.Length == 0, "Portable scaffold must accept the same modified source fixture: " + portable.Error);
    Assert(Snapshot(portableTarget).Keys.Order(StringComparer.Ordinal).SequenceEqual(expectedFiles.Order(StringComparer.Ordinal)),
        "Expected the complete portable scaffold, including its project.");
    using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(portableTarget, "engine-source.json")));
    var observedPolicy = manifest.RootElement.GetProperty("inputs").EnumerateArray()
        .Single(input => input.GetProperty("path").GetString() == "Directory.Packages.props");
    Assert(observedPolicy.GetProperty("sha256").GetString() == modifiedHash, "Portable scaffold must record the modified policy bytes.");
});

Check("scaffold-requires-only-selected-profile-source-inputs", () =>
{
    var source = CreateSourceFixture(Scope(), includeSmallApi: true);
    var catalog = Path.Combine(source, "src", "Cehpalon.Engine.Transports.GraphQL", "GraphQLOperationCatalog.cs");
    var original = File.ReadAllBytes(catalog);
    File.Delete(catalog);

    var portableTarget = Path.Combine(Scope(), "consumer");
    var portable = Run([.. NewArguments(portableTarget, root: source), "--profile", "portable-request-reply"]);
    Assert(portable.Code == 0 && portable.Error.Length == 0, "Portable scaffold must not require the GraphQL catalog: " + portable.Error);
    Assert(Snapshot(portableTarget).Keys.Order(StringComparer.Ordinal).SequenceEqual(expectedFiles.Order(StringComparer.Ordinal)),
        "Expected the complete nine-file portable scaffold.");

    var smallParent = Scope();
    var smallTarget = Path.Combine(smallParent, "consumer");
    string[] smallArgs = [.. NewArguments(smallTarget, root: source), "--profile", "small-api"];
    var rejected = Run(smallArgs);
    Assert(rejected.Code == 3 && rejected.Output.Length == 0, "Missing Small API source input must return exit 3 with empty stdout.");
    Assert(rejected.Error == """{"success":false,"code":"path.io","message":"The source, configuration or output path could not be safely read or written."}""" + Environment.NewLine,
        "Expected one structured path.io error on stderr.");
    AssertNoPublish(smallParent, smallTarget);

    File.WriteAllBytes(catalog, original);
    var retry = Run(smallArgs);
    Assert(retry.Code == 0 && retry.Error.Length == 0, "Small API must scaffold to the same destination after restoring the catalog: " + retry.Error);
    Assert(Snapshot(smallTarget).Keys.Order(StringComparer.Ordinal).SequenceEqual(smallFiles.Order(StringComparer.Ordinal)),
        "Expected the complete Small API scaffold.");
});

Check("scaffold-preserves-sdk-and-nuget-policy-bytes", () =>
{
    var source = CreateSourceFixture(Scope(), includeSmallApi: true);
    var policyInputs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    foreach (var fileName in new[] { "global.json", "NuGet.Config" })
    {
        var input = Path.Combine(source, fileName);
        var original = File.ReadAllBytes(input);
        var text = Encoding.UTF8.GetString(original).ReplaceLineEndings("\r\n")
            .Replace("\r\n ", "\r\n   ", StringComparison.Ordinal);
        if (fileName == "NuGet.Config")
        {
            const string rootTag = "<configuration>";
            Assert(text.Contains(rootTag, StringComparison.Ordinal), "Expected the NuGet configuration root in the fixture.");
            text = text.Replace(rootTag, rootTag + "\r\n    <!-- Policy formatting fixture -->", StringComparison.Ordinal);
        }
        File.WriteAllBytes(input, Encoding.UTF8.GetBytes(text));
        var formatted = File.ReadAllBytes(input);
        Assert(!formatted.AsSpan().SequenceEqual(original), $"{fileName} fixture must differ from the checkout bytes.");
        policyInputs.Add(fileName, formatted);
    }

    foreach (var profile in new[] { "portable-request-reply", "small-api" })
    {
        var target = Path.Combine(Scope(), "consumer");
        var result = Run([.. NewArguments(target, root: source), "--profile", profile]);
        Assert(result.Code == 0 && result.Error.Length == 0, $"{profile} must accept the reformatted policy files: {result.Error}");
        using var report = JsonDocument.Parse(result.Output);
        Assert(report.RootElement.GetProperty("profile").GetString() == profile, $"Expected the {profile} scaffold.");
        foreach (var (fileName, before) in policyInputs)
        {
            Assert(File.ReadAllBytes(Path.Combine(target, fileName)).AsSpan().SequenceEqual(before),
                $"{profile} must copy {fileName} byte-for-byte from the fixture.");
            Assert(File.ReadAllBytes(Path.Combine(source, fileName)).AsSpan().SequenceEqual(before),
                $"{profile} must leave the fixture's {fileName} bytes unchanged.");
        }
    }
});

Check("small-api-exact-files-determinism-and-profile-specific-validation", () =>
{
    var parent = Scope(); var first = Path.Combine(parent, "first"); var second = Path.Combine(parent, "second");
    Assert(Run(SmallArguments(first)).Code == 0); Assert(Run(SmallArguments(second)).Code == 0);
    Assert(Directory.EnumerateFiles(first).Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(smallFiles.Order(StringComparer.Ordinal)));
    SameSnapshot(Snapshot(first), second);
    using var sdkPolicy = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(first, "global.json")));
    Assert(sdkPolicy.RootElement.GetProperty("sdk").GetProperty("version").GetString() == "11.0.100");
    Assert(sdkPolicy.RootElement.GetProperty("sdk").GetProperty("allowPrerelease").ValueKind == JsonValueKind.False);
    var projectText = File.ReadAllText(Path.Combine(first, "Consumer.csproj"));
    Assert(projectText.Contains("Microsoft.AspNetCore.Authentication.JwtBearer\" Version=\"[11.0.0]\"", StringComparison.Ordinal));
    Assert(projectText.Contains("""<PackageReference Include="Microsoft.Bcl.Cryptography" Version="[10.0.16]" />""", StringComparison.Ordinal));
    Assert(!projectText.Contains("-rc.", StringComparison.Ordinal), "A generated current project must not retain an RC package reference.");
    foreach (var name in new[] { "appsettings.json", "appsettings.graphql.json", "appsettings.graphql-only.json", "appsettings.off.json" })
    {
        var config = Path.Combine(first, name); var before = Snapshot(first);
        var result = Run("validate", "--profile", "small-api", "--config", config);
        AssertConfigByteSuccess(result, "small-api");
        SameSnapshot(before, first);
    }
    Assert(Run("validate", "--config", Path.Combine(first, "appsettings.json")).Code == 2,
        "Small API config must not be silently accepted by the portable catalog.");
});

Check("small-api-subject-rate-limit-is-opt-in-429-and-subject-keyed", () =>
{
    // Source pins only; the generated --self-test-rate-limit is the behavioral proof.
    var target = Path.Combine(Scope(), "rate");
    Assert(Run(SmallArguments(target)).Code == 0);
    var host = File.ReadAllText(Path.Combine(target, "FixtureHost.cs"));
    var program = File.ReadAllText(Path.Combine(target, "Program.cs"));
    var readme = File.ReadAllText(Path.Combine(target, "README.md"));
    foreach (var expected in new[]
    {
        "if (requestsPerMinutePerSubject is int permits)",
        "o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;",
        "PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0",
        "JwtFixture.One(http.User, \"iss\")", "JwtFixture.One(http.User, \"sub\")",
        ": RateLimitPartition.GetNoLimiter(\"unauthenticated\"));",
        "if (requestsPerMinutePerSubject is not null) app.UseRateLimiter();",
        "TransportCatalog.MapHttp(requestsPerMinutePerSubject is null ? app : app.MapGroup(\"\").RequireRateLimiting(SubjectRatePolicy));",
        "if (requestsPerMinutePerSubject is not null) graphQLEndpoint.RequireRateLimiting(SubjectRatePolicy);",
    })
        Assert(host.Contains(expected, StringComparison.Ordinal), "Generated host lacks: " + expected);
    var authorization = host.IndexOf("app.UseAuthentication();app.UseAuthorization();", StringComparison.Ordinal);
    var limiter = host.IndexOf("app.UseRateLimiter();", StringComparison.Ordinal);
    Assert(authorization >= 0 && limiter > authorization, "The limiter must follow authentication and authorization.");
    var partitionStart = host.IndexOf("public static string? SubjectPartition(HttpContext http)", StringComparison.Ordinal);
    var partitionEnd = host.IndexOf("public static ActivationPlan Compile", partitionStart, StringComparison.Ordinal);
    Assert(partitionStart >= 0 && partitionEnd > partitionStart
        && !host[partitionStart..partitionEnd].Contains("Request", StringComparison.Ordinal), "The partition must not read request input.");
    Assert(program.Contains("\"--max-requests-per-minute-per-subject\"", StringComparison.Ordinal)
        && program.Contains("Failure(\"usage.max_requests_per_minute_per_subject\", 2)", StringComparison.Ordinal)
        && program.Contains("SelfTest.RunRateLimit(options[\"--output\"])", StringComparison.Ordinal));
    Assert(readme.Contains("--max-requests-per-minute-per-subject", StringComparison.Ordinal)
        && readme.Contains("No throughput or fairness claim.", StringComparison.Ordinal));
});

foreach (var capability in new[] { "worker", "database", "cache", "broker", "ai", "retrieval", "grpc", "sse" })
{
    Check("small-api-pure-validation-rejects-unsupported-" + capability, () =>
    {
        var parent = Scope(); var target = Path.Combine(parent, "consumer"); Assert(Run(SmallArguments(target)).Code == 0);
        var path = Path.Combine(target, "appsettings.json");
        var config = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        config["Cehpalon"]!["Modules"]![capability] = new System.Text.Json.Nodes.JsonObject { ["Enabled"] = true };
        File.WriteAllText(path, config.ToJsonString()); var before = Snapshot(target);
        var result = Run("validate", "--profile", "small-api", "--config", path);
        AssertDiagnostic(result, "config.capability"); SameSnapshot(before, target);
    });
}

string CapabilityConfig(string path, string fixtureValue, params string[] enabledModules)
{
    var modules = string.Join(",", enabledModules.Select(id => "\"" + id + "\":{\"Enabled\":true}"));
    File.WriteAllText(path, $$"""
        {
          "Unrelated": "{{fixtureValue}}",
          "Cehpalon": {
            "SchemaVersion": 1, "Architecture": "Modular", "Topology": "SingleProcess", "Pattern": "RequestReply",
            "Modules": { {{modules}} }
          }
        }
        """);
    return path;
}

void AssertCapabilityDiagnostic(CliResult result, string[] unsupported, string? redacted = null)
{
    AssertDiagnostic(result, "config.capability", redacted);
    var expected = $$"""{"success":false,"code":"config.capability","message":"The small-api profile supports only host, API, GraphQL and JSON-RPC activation; disable unsupported capabilities.","unsupported":{{JsonSerializer.Serialize(unsupported)}},"supported":["api","graphql","host","jsonrpc"]}""";
    Assert(result.Error == expected + Environment.NewLine, "Unexpected capability rejection stderr: " + result.Error);
}

foreach (var capability in new[] { "worker", "database", "cache", "broker", "ai", "retrieval", "grpc", "sse" })
{
    Check("small-api-capability-diagnostic-lists-only-" + capability, () =>
    {
        var path = CapabilityConfig(Path.Combine(Scope(), "config.json"), "unrelated-fixture", capability);
        AssertCapabilityDiagnostic(Run("validate", "--profile", "small-api", "--config", path), [capability]);
    });
}

Check("small-api-capability-diagnostic-lists-sorted-unique-unsupported-only", () =>
{
    const string unrelated = "unrelated-config-value-fixture";
    var path = CapabilityConfig(Path.Combine(Scope(), "config.json"), unrelated, "worker", "sse", "graphql", "database", "api", "grpc", "cache", "ai");
    AssertCapabilityDiagnostic(Run("validate", "--profile", "small-api", "--config", path), ["ai", "cache", "database", "grpc", "sse", "worker"], unrelated);
});

Check("small-api-unknown-module-rejection-precedes-capability-diagnostic", () =>
{
    const string unknown = "unknown-module-fixture";
    var path = CapabilityConfig(Path.Combine(Scope(), "config.json"), "unrelated-fixture", "worker", "grpc", "sse", unknown);
    var result = Run("validate", "--profile", "small-api", "--config", path);
    AssertDiagnostic(result, "config.invalid", unknown, "CFG_UNKNOWN_MODULE");
    Assert(result.Error == """{"success":false,"code":"config.invalid","message":"Configuration was rejected before activation.","diagnostics":[{"code":"CFG_UNKNOWN_MODULE","path":"$.Cehpalon","message":"Configuration violates the selected profile."}]}""" + Environment.NewLine,
        "Invalid configuration must keep its existing stderr shape.");
});

Check("small-api-unknown-option-rejection-keeps-exact-stderr", () =>
{
    var result = Run("validate", "--profile", "small-api", "--unknown", "rejected-option-fixture");
    AssertDiagnostic(result, "usage.option", "rejected-option-fixture");
    Assert(result.Error == """{"success":false,"code":"usage.option","message":"Unknown option; use cehpalon validate --help."}""" + Environment.NewLine);
});

Check("small-api-missing-config-rejection-keeps-exact-stderr", () =>
{
    var path = Path.Combine(Scope(), "missing.json");
    var result = Run("validate", "--profile", "small-api", "--config", path);
    Assert(result.Code == 3 && result.Output.Length == 0);
    Assert(result.Error == """{"success":false,"code":"path.io","message":"The source, configuration or output path could not be safely read or written."}""" + Environment.NewLine);
});

Check("small-api-jsonrpc-capability-explicitly-selects-host", () =>
{
    var path = CapabilityConfig(Path.Combine(Scope(), "config.json"), "unrelated-fixture", "jsonrpc");
    var result = Run("validate", "--profile", "small-api", "--config", path);
    Assert(result.Code == 0 && result.Error.Length == 0);
    using var report = JsonDocument.Parse(result.Output);
    var order = report.RootElement.GetProperty("activationOrder").EnumerateArray().Select(x => x.GetString());
    Assert(order.SequenceEqual(new[] { "host", "jsonrpc" }));
});

for (var position = 1; position <= smallFiles.Length; position++)
foreach (var after in new[] { false, true })
{
    var fault = position; var afterWrite = after;
    Check($"small-api-write-failure-{fault}-{afterWrite}-preserves-neighbor", () =>
    {
        var parent = Scope(); var target = Path.Combine(parent, "consumer"); var neighbor = Path.Combine(parent, "neighbor.txt");
        File.WriteAllText(neighbor, "unrelated bytes"); var before = Snapshot(parent);
        var physical = new PhysicalToolingFileSystem(); var writes = 0;
        var fs = new DelegatingFileSystem((path, bytes) =>
        {
            writes++;
            if (writes == fault && !afterWrite) throw new IOException("SUPER_SECRET_FAILURE");
            physical.WriteAllBytes(path, bytes);
            if (writes == fault && afterWrite) throw new IOException("SUPER_SECRET_FAILURE");
        }, physical.MoveDirectory);
        var result = Invoke(SmallArguments(target), fs);
        Assert(result.Code == 3 && writes == fault && !result.Error.Contains("SUPER_SECRET_FAILURE", StringComparison.Ordinal));
        Assert(!Directory.Exists(target) && !Directory.EnumerateDirectories(parent).Any()); SameSnapshot(before, parent);
    });
}

Check("small-api-publication-collision-keeps-outsider-bytes", () =>
{
    var parent = Scope(); var target = Path.Combine(parent, "consumer"); var physical = new PhysicalToolingFileSystem();
    var fs = new DelegatingFileSystem(physical.WriteAllBytes, (stage, destination) =>
    {
        Directory.CreateDirectory(destination); File.WriteAllText(Path.Combine(destination, "outsider.txt"), "owned by another writer");
        physical.MoveDirectory(stage, destination);
    });
    Assert(Invoke(SmallArguments(target), fs).Code == 3);
    Assert(File.ReadAllText(Path.Combine(target, "outsider.txt")) == "owned by another writer");
    Assert(Directory.EnumerateDirectories(parent).Single() == target && Directory.EnumerateFiles(target).Count() == 1);
});

Check("small-api-publication-io-failure-cleans-owned-stage-and-allows-retry", () =>
{
    var parent = Scope();
    var target = Path.Combine(parent, "consumer");
    var neighbor = Path.Combine(parent, "neighbor.bin");
    byte[] sentinel = [0, 255, 13, 10, 1];
    File.WriteAllBytes(neighbor, sentinel);
    var physical = new PhysicalToolingFileSystem();
    var moves = 0;
    Dictionary<string, string>? staged = null;
    var fs = new DelegatingFileSystem(physical.WriteAllBytes, (stage, destination) =>
    {
        moves++;
        Assert(destination == target && Path.GetDirectoryName(stage) == parent, "Expected a sibling stage for the requested target.");
        Assert(!Directory.Exists(target) && !File.Exists(target), "Target already exists at publication.");
        var files = Snapshot(stage);
        Assert(files.Keys.Order(StringComparer.Ordinal).SequenceEqual(smallFiles.Order(StringComparer.Ordinal))
            && !Directory.EnumerateDirectories(stage).Any(), "Publication attempted without the exact Small API scaffold in staging.");
        staged = files;
        throw new IOException("Injected Small API publication failure (private detail).");
    });

    var result = Invoke(SmallArguments(target), fs);
    Assert(moves == 1 && staged is not null, "Expected exactly one publish attempt to reach the injected fault.");
    Assert(result.Code == 3 && result.Output.Length == 0, "Expected exit 3 and empty stdout after publication failure.");
    Assert(result.Error == """{"success":false,"code":"path.io","message":"The source, configuration or output path could not be safely read or written."}""" + Environment.NewLine,
        "Expected the fixed path.io stderr line without exception details.");
    Assert(Directory.EnumerateFileSystemEntries(parent).SequenceEqual([neighbor]), "Failure left a target or staging residue, or removed the neighbor.");
    Assert(File.ReadAllBytes(neighbor).SequenceEqual(sentinel), "Failure changed neighboring bytes.");

    var retry = Run(SmallArguments(target));
    Assert(retry.Code == 0 && retry.Error.Length == 0, "Retry at the same target failed: " + retry.Error);
    SameSnapshot(staged!, target);
});

// Keep the fixtures only when a check failed, for investigation; otherwise remove the
// whole run root. Removal is retried because a scanner can briefly hold fixture files.
var fixtureCleanup = failures != 0 ? "retained: checks failed" : RemoveFixtureRoot(runRoot);

var output = new
{
    schemaVersion = 1,
    timestampUtc = DateTimeOffset.UtcNow,
    runtime = RuntimeInformation.FrameworkDescription,
    os = RuntimeInformation.OSDescription,
    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    scope = "Experimental portable CLI contracts: parsing, deterministic file generation, non-destructive path handling and config validation. Not generated-consumer compilation, real transports/providers, deployment qualification, full tooling acceptance or performance proof.",
    fixtureRoot = runRoot,
    fixtureCleanup,
    passed = checks.Count - failures,
    failed = failures,
    tests = checks
};
var json = JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true });
var outputArgument = args.SingleOrDefault(value => value.StartsWith("--output=", StringComparison.Ordinal));
if (outputArgument is not null)
{
    var path = Path.GetFullPath(outputArgument[9..]);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, json + "\n", new UTF8Encoding(false));
}
Console.WriteLine(json);
return failures == 0 ? 0 : 1;

static string RemoveFixtureRoot(string root)
{
    // Directory.Delete removes symlinks and junctions without following them.
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            Directory.Delete(root, recursive: true);
            return "removed";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!Directory.Exists(root)) return "removed";
            if (attempt == 10) return "retained: removal failed";
            Thread.Sleep(50 * attempt);
        }
    }
}

static string FindEngineRoot()
{
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        if (File.Exists(Path.Combine(directory.FullName, "src", "Cehpalon.Engine.Core", "Cehpalon.Engine.Core.csproj")))
            return directory.FullName;
    throw new InvalidOperationException("Cannot locate Engine source root.");
}

sealed record CliResult(int Code, string Output, string Error);

sealed class DelegatingFileSystem(Action<string, byte[]> write, Action<string, string> move) : IToolingFileSystem
{
    public void WriteAllBytes(string path, byte[] bytes) => write(path, bytes);
    public void MoveDirectory(string source, string destination) => move(source, destination);
}
