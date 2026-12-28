using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace GoiModInstaller.Core.Services;

/// <summary>
/// Cross-platform .NET assembly version reader that reads PE metadata directly via
/// <see cref="PEReader"/> and <see cref="MetadataReader"/> without OS-specific Win32 calls.
/// </summary>
public static class AssemblyVersionReader
{
    public static string? ReadNormalizedVersion(string dllPath)
    {
        if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
            return null;

        try
        {
            using var stream = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var peReader = new PEReader(stream);

            if (peReader.HasMetadata)
            {
                var reader = peReader.GetMetadataReader();

                // 1. Prefer AssemblyFileVersionAttribute (matches <Version> in SDK-style csproj).
                var fileVersion = TryReadAssemblyStringAttribute(reader, "AssemblyFileVersionAttribute");
                if (VersionHelper.TryNormalize(fileVersion, out var normFile, out _))
                    return normFile;

                // 2. Try AssemblyInformationalVersionAttribute.
                var infoVersion = TryReadAssemblyStringAttribute(reader, "AssemblyInformationalVersionAttribute");
                if (VersionHelper.TryNormalize(infoVersion, out var normInfo, out _))
                    return normInfo;

                // 3. Fall back to AssemblyDefinition.Version.
                if (reader.IsAssembly)
                {
                    var asmVersion = reader.GetAssemblyDefinition().Version;
                    var minor = Math.Max(0, asmVersion.Minor);
                    var build = Math.Max(0, asmVersion.Build);
                    return $"{asmVersion.Major}.{minor}.{build}";
                }
            }
        }
        catch
        {
            // Fall through to FileVersionInfo fallback.
        }

        try
        {
            var info = FileVersionInfo.GetVersionInfo(dllPath);
            if (!string.IsNullOrWhiteSpace(info.FileVersion) &&
                VersionHelper.TryNormalize(info.FileVersion, out var norm, out _))
            {
                return norm;
            }
        }
        catch
        {
            // Ignore unreadable binaries.
        }

        return null;
    }

    private static string? TryReadAssemblyStringAttribute(MetadataReader reader, string attributeShortName)
    {
        if (!reader.IsAssembly)
            return null;

        var assemblyDef = reader.GetAssemblyDefinition();
        foreach (var handle in assemblyDef.GetCustomAttributes())
        {
            var attr = reader.GetCustomAttribute(handle);
            var attrName = GetAttributeTypeName(reader, attr.Constructor);
            if (!string.Equals(attrName, attributeShortName, StringComparison.Ordinal))
                continue;

            var valueReader = reader.GetBlobReader(attr.Value);
            // ECMA-335 CustomAttribute blob begins with prolog 0x0001.
            if (valueReader.RemainingBytes < 3 || valueReader.ReadUInt16() != 1)
                continue;

            var value = valueReader.ReadSerializedString();
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }

    private static string? GetAttributeTypeName(MetadataReader reader, EntityHandle constructorHandle)
    {
        EntityHandle typeHandle;
        if (constructorHandle.Kind == HandleKind.MemberReference)
        {
            typeHandle = reader.GetMemberReference((MemberReferenceHandle)constructorHandle).Parent;
        }
        else if (constructorHandle.Kind == HandleKind.MethodDefinition)
        {
            typeHandle = reader.GetMethodDefinition((MethodDefinitionHandle)constructorHandle).GetDeclaringType();
        }
        else
        {
            return null;
        }

        return typeHandle.Kind switch
        {
            HandleKind.TypeReference => reader.GetString(reader.GetTypeReference((TypeReferenceHandle)typeHandle).Name),
            HandleKind.TypeDefinition => reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)typeHandle).Name),
            _ => null
        };
    }
}
