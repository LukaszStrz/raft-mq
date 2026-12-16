// Checks the NuGet packages that `dotnet pack` produced before they are uploaded or published.
//
// Usage: dotnet run eng/verify-packages.cs -- <packages-dir> <tfm> [<tfm> ...]
// Example: dotnet run eng/verify-packages.cs -- artifacts/packages net10.0 net11.0
//
// For every .nupkg in the folder it checks the nuspec metadata (description, authors, MIT license
// expression, icon, README, project and repository URLs with the commit), that each target framework
// has its assembly, XML docs and dependency group, and that the matching .snupkg holds a portable PDB
// per framework that matches the assembly, carries SourceLink to GitHub and covers every source file.
// It also checks that no netX.0 dependency group asks for a framework package (Microsoft.Extensions.*,
// System.*, Microsoft.Bcl.*) from a later .NET major than X, which would push consumers on that
// framework onto app-local copies of newer framework assemblies.
// Errors are printed as GitHub Actions annotations, and the exit code is 1 if any check fails.

using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: dotnet run eng/verify-packages.cs -- <packages-dir> <tfm> [<tfm> ...]");
    return 2;
}

var directory = args[0];
var frameworks = args[1..];
var errors = new List<string>();

var packages = Directory.Exists(directory)
    ? Directory.GetFiles(directory, "*.nupkg").Order(StringComparer.Ordinal).ToArray()
    : [];
if (packages.Length == 0)
{
    errors.Add($"No .nupkg files found in '{directory}'.");
}

foreach (var package in packages)
{
    var name = Path.GetFileName(package);
    var before = errors.Count;
    void Fail(string message) => errors.Add($"{name}: {message}");

    using var nupkg = ZipFile.OpenRead(package);
    var entries = nupkg.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);

    var nuspecEntry = nupkg.Entries.SingleOrDefault(e => !e.FullName.Contains('/', StringComparison.Ordinal)
        && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
    if (nuspecEntry is null)
    {
        Fail("no .nuspec file at the package root.");
        continue;
    }

    XElement metadata;
    using (var stream = nuspecEntry.Open())
    {
        var root = XDocument.Load(stream).Root!;
        metadata = root.Element(root.Name.Namespace + "metadata")!;
    }

    var ns = metadata.Name.Namespace;
    string? Value(string element) => metadata.Element(ns + element)?.Value.Trim();
    string? Attribute(string element, string attribute) => metadata.Element(ns + element)?.Attribute(attribute)?.Value;

    var id = Value("id") ?? "";
    foreach (var required in new[] { "id", "version", "description", "authors", "copyright", "tags", "projectUrl" })
    {
        if (string.IsNullOrEmpty(Value(required)))
        {
            Fail($"nuspec has no <{required}>.");
        }
    }

    if (Attribute("license", "type") != "expression" || Value("license") != "MIT")
    {
        Fail("license is not the expression 'MIT'.");
    }

    foreach (var file in new[] { "icon", "readme" })
    {
        var path = Value(file);
        if (string.IsNullOrEmpty(path))
        {
            Fail($"nuspec has no <{file}>.");
        }
        else if (!entries.Contains(path.Replace('\\', '/')))
        {
            Fail($"<{file}> names '{path}', which is not in the package.");
        }
    }

    if (Attribute("repository", "type") != "git"
        || Attribute("repository", "url")?.StartsWith("https://github.com/", StringComparison.Ordinal) != true)
    {
        Fail("<repository> is missing or is not a git repository on github.com.");
    }

    if (!Regex.IsMatch(Attribute("repository", "commit") ?? "", "^[0-9a-f]{40}$"))
    {
        Fail("<repository> has no commit (SourceLink needs the commit the package was built from).");
    }

    var dependencyGroups = metadata.Element(ns + "dependencies")?.Elements(ns + "group")
        .Select(g => g.Attribute("targetFramework")?.Value ?? "")
        .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
    var libFrameworks = entries.Where(e => e.StartsWith("lib/", StringComparison.Ordinal))
        .Select(e => e.Split('/')[1])
        .ToHashSet(StringComparer.Ordinal);
    foreach (var extra in libFrameworks.Except(frameworks))
    {
        Fail($"unexpected target framework lib/{extra}.");
    }

    var symbolsPath = Path.ChangeExtension(package, ".snupkg");
    using var snupkg = File.Exists(symbolsPath) ? ZipFile.OpenRead(symbolsPath) : null;
    if (snupkg is null)
    {
        Fail($"symbol package {Path.GetFileName(symbolsPath)} is missing.");
    }

    foreach (var tfm in frameworks)
    {
        var dllPath = $"lib/{tfm}/{id}.dll";
        foreach (var file in new[] { dllPath, $"lib/{tfm}/{id}.xml" })
        {
            if (!entries.Contains(file))
            {
                Fail($"{file} is missing.");
            }
        }

        if (!dependencyGroups.Contains(tfm))
        {
            Fail($"no dependency group for {tfm}.");
        }

        CheckFrameworkDependencies(metadata, tfm, Fail);

        var pdbEntry = snupkg?.GetEntry($"lib/{tfm}/{id}.pdb");
        if (snupkg is not null && pdbEntry is null)
        {
            Fail($"symbol package has no lib/{tfm}/{id}.pdb.");
        }

        var dllEntry = nupkg.GetEntry(dllPath);
        if (dllEntry is not null && pdbEntry is not null)
        {
            CheckSymbols(ReadAll(dllEntry), ReadAll(pdbEntry), $"lib/{tfm}", Fail);
        }
    }

    if (errors.Count == before)
    {
        Console.WriteLine($"OK  {name} ({string.Join(", ", frameworks)})");
    }
}

foreach (var error in errors)
{
    Console.WriteLine($"::error::{error}");
}

return errors.Count == 0 ? 0 : 1;

// A netX.0 dependency group must not ask for a framework package from a later .NET major than X.
static void CheckFrameworkDependencies(XElement metadata, string tfm, Action<string> fail)
{
    var match = Regex.Match(tfm, @"^net(\d+)\.\d+$");
    if (!match.Success)
    {
        return;
    }

    var frameworkMajor = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    var ns = metadata.Name.Namespace;
    var group = metadata.Element(ns + "dependencies")?.Elements(ns + "group")
        .FirstOrDefault(g => string.Equals(g.Attribute("targetFramework")?.Value, tfm, StringComparison.OrdinalIgnoreCase));
    foreach (var dependency in group?.Elements(ns + "dependency") ?? [])
    {
        var dependencyId = dependency.Attribute("id")?.Value ?? "";
        if (!dependencyId.StartsWith("Microsoft.Extensions.", StringComparison.OrdinalIgnoreCase)
            && !dependencyId.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            && !dependencyId.StartsWith("Microsoft.Bcl.", StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        // A NuGet version range such as "[11.0.1, )" or "11.0.1": its lower bound is the floor consumers get.
        var range = dependency.Attribute("version")?.Value ?? "";
        var floor = Regex.Match(range, @"\d+");
        if (floor.Success
            && int.Parse(floor.Value, System.Globalization.CultureInfo.InvariantCulture) > frameworkMajor)
        {
            fail($"the {tfm} dependency group asks for {dependencyId} {range}, from a later .NET than {tfm}.");
        }
    }
}

static byte[] ReadAll(ZipArchiveEntry entry)
{
    using var stream = entry.Open();
    using var buffer = new MemoryStream();
    stream.CopyTo(buffer);
    return buffer.ToArray();
}

static void CheckSymbols(byte[] dll, byte[] pdb, string folder, Action<string> fail)
{
    var sourceLinkKind = new Guid("CC110556-A091-4D38-9FEC-25AB9A351A6A");
    var embeddedSourceKind = new Guid("0E8A571B-6926-466E-B4AD-8AB04611F5FE");

    using var peReader = new PEReader(new MemoryStream(dll));
    var codeView = peReader.ReadDebugDirectory().FirstOrDefault(e => e.Type == DebugDirectoryEntryType.CodeView);
    if (codeView.Type != DebugDirectoryEntryType.CodeView)
    {
        fail($"{folder}: the assembly has no CodeView debug entry.");
        return;
    }

    using var pdbProvider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(pdb));
    MetadataReader reader;
    try
    {
        reader = pdbProvider.GetMetadataReader();
    }
    catch (BadImageFormatException)
    {
        fail($"{folder}: the .pdb is not a portable PDB.");
        return;
    }

    var pdbGuid = new Guid(reader.DebugMetadataHeader!.Id.AsSpan(0, 16));
    if (peReader.ReadCodeViewDebugDirectoryData(codeView).Guid != pdbGuid)
    {
        fail($"{folder}: the .pdb in the symbol package does not match the assembly.");
    }

    string? sourceLink = null;
    var embedded = new HashSet<DocumentHandle>();
    foreach (var handle in reader.CustomDebugInformation)
    {
        var info = reader.GetCustomDebugInformation(handle);
        var kind = reader.GetGuid(info.Kind);
        if (kind == sourceLinkKind && info.Parent.Kind == HandleKind.ModuleDefinition)
        {
            sourceLink = System.Text.Encoding.UTF8.GetString(reader.GetBlobBytes(info.Value));
        }
        else if (kind == embeddedSourceKind && info.Parent.Kind == HandleKind.Document)
        {
            embedded.Add((DocumentHandle)info.Parent);
        }
    }

    if (sourceLink is null)
    {
        fail($"{folder}: the .pdb has no SourceLink.");
        return;
    }

    var mappings = new List<(string Path, string Url)>();
    using (var json = JsonDocument.Parse(sourceLink))
    {
        foreach (var property in json.RootElement.GetProperty("documents").EnumerateObject())
        {
            mappings.Add((property.Name, property.Value.GetString() ?? ""));
        }
    }

    if (!mappings.Any(m => m.Url.StartsWith("https://raw.githubusercontent.com/", StringComparison.Ordinal)))
    {
        fail($"{folder}: SourceLink does not point at raw.githubusercontent.com.");
    }

    foreach (var handle in reader.Documents)
    {
        var path = reader.GetString(reader.GetDocument(handle).Name);
        var linked = mappings.Any(m => m.Path.EndsWith('*')
            ? path.StartsWith(m.Path[..^1], StringComparison.Ordinal)
            : path == m.Path);
        if (!linked && !embedded.Contains(handle))
        {
            fail($"{folder}: source file '{path}' is neither SourceLinked nor embedded in the .pdb.");
        }
    }
}
