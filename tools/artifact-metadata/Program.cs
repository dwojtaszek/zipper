using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]))
{
    Console.Error.WriteLine("Usage: artifact-metadata <assembly-path>");
    return 1;
}

var path = args[0];
if (!File.Exists(path))
{
    Console.Error.WriteLine($"Assembly file not found: {path}");
    return 1;
}

try
{
    await using var stream = File.OpenRead(path);
    using var pe = new PEReader(stream);
    if (!pe.HasMetadata)
    {
        Console.Error.WriteLine($"PE file does not contain .NET metadata: {path}");
        return 1;
    }

    var metadata = pe.GetMetadataReader();
    if (!metadata.IsAssembly)
    {
        Console.Error.WriteLine($"PE file does not contain an assembly manifest: {path}");
        return 1;
    }

    var result = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["assemblyVersion"] = metadata.GetAssemblyDefinition().Version.ToString(),
    };
    foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
    {
        var attribute = metadata.GetCustomAttribute(handle);
        if (attribute.Constructor.Kind != HandleKind.MemberReference)
            continue;
        var member = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        if (member.Parent.Kind != HandleKind.TypeReference)
            continue;
        var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
        var name = metadata.GetString(type.Name);
        var isTarget = string.Equals(name, "AssemblyInformationalVersionAttribute", StringComparison.Ordinal)
            || string.Equals(name, "AssemblyFileVersionAttribute", StringComparison.Ordinal)
            || string.Equals(name, "AssemblyMetadataAttribute", StringComparison.Ordinal);
        if (!isTarget)
            continue;
        var reader = metadata.GetBlobReader(attribute.Value);
        if (reader.ReadUInt16() != 1)
            throw new InvalidDataException("Invalid attribute prolog");
        if (string.Equals(name, "AssemblyInformationalVersionAttribute", StringComparison.Ordinal))
        {
            var value = reader.ReadSerializedString();
            if (value is not null)
                result["informationalVersion"] = value;
        }
        else if (string.Equals(name, "AssemblyFileVersionAttribute", StringComparison.Ordinal))
        {
            var value = reader.ReadSerializedString();
            if (value is not null)
                result["fileVersion"] = value;
        }
        else
        {
            var key = reader.ReadSerializedString();
            var value = reader.ReadSerializedString();
            if (string.Equals(key, "SourceRevisionId", StringComparison.Ordinal) && value is not null)
                result["sourceRevision"] = value;
        }
    }
    Console.WriteLine(JsonSerializer.Serialize(result));
    return 0;
}
catch (Exception ex) when (ex is BadImageFormatException or InvalidDataException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Invalid PE or metadata image '{path}': {ex.Message}");
    return 1;
}
