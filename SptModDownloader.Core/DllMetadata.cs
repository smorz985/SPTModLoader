using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace SptModDownloader.Core;

/// <summary>A dependency a mod declares: the GUID it needs and the versions it accepts.</summary>
/// <param name="Range">npm-style range for server mods ("^3.0.0"), a minimum version for client plugins, or null for any.</param>
/// <param name="Hard">False for BepInEx soft dependencies (used when present, fine when absent).</param>
public sealed record DllDependency(string Guid, string? Range, bool Hard, bool IsMinimum);

/// <summary>What a mod dll says about itself, read the way SPT and BepInEx read it.</summary>
public readonly record struct DllInfo(
    string? Guid,
    string? Name,
    string? Version,
    string Source,
    string? SptVersion = null,
    IReadOnlyList<DllDependency>? Dependencies = null,
    IReadOnlyList<string>? Incompatibilities = null)
{
    public bool IsMod => !Source.StartsWith("file version", StringComparison.Ordinal);
    public IReadOnlyList<DllDependency> Deps => Dependencies ?? [];
    public IReadOnlyList<string> Incompatible => Incompatibilities ?? [];
}

/// <summary>
/// Reads mod metadata from a dll without loading it.
/// Client: [BepInPlugin(guid, name, version)], [BepInDependency], [BepInIncompatibility].
/// Server (SPT 4.x): the record implementing IModMetadata (4.0: deriving AbstractModMetadata). Its
/// values are constants in its constructor IL: ModGuid, Name, Version, SptVersion (a range),
/// ModDependencies (guid to range) and Incompatibilities. When Version is computed from the assembly
/// version, that is used, as SPT does.
/// Otherwise falls back to the assembly's informational version.
/// </summary>
public static class DllMetadata
{
    public static DllInfo? Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Read(stream, Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static DllInfo? Read(Stream stream, string fileName)
    {
        try
        {
            using var pe = new PEReader(stream, PEStreamOptions.PrefetchEntireImage);
            if (!pe.HasMetadata)
            {
                return null;
            }

            var md = pe.GetMetadataReader();
            return ReadBepInPlugin(md) ?? ReadServerMetadata(md, pe) ?? ReadAssemblyVersion(md, fileName);
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    // ---------- client ----------

    private static DllInfo? ReadBepInPlugin(MetadataReader md)
    {
        DllInfo? plugin = null;
        var deps = new List<DllDependency>();
        var incompatible = new List<string>();
        foreach (var handle in md.CustomAttributes)
        {
            var attr = md.GetCustomAttribute(handle);
            var name = AttributeName(md, attr);
            if (name is not ("BepInPlugin" or "BepInDependency" or "BepInIncompatibility"))
            {
                continue;
            }

            var blob = md.GetBlobReader(attr.Value);
            if (blob.ReadUInt16() != 1)
            {
                continue;
            }

            switch (name)
            {
                case "BepInPlugin":
                    var guid = blob.ReadSerializedString();
                    var pluginName = blob.ReadSerializedString();
                    var version = blob.ReadSerializedString();
                    plugin ??= new DllInfo(guid, pluginName, version, $"BepInPlugin {guid} \"{pluginName}\" {version}");
                    break;

                case "BepInDependency":
                    var depGuid = blob.ReadSerializedString();
                    if (depGuid is null)
                    {
                        break;
                    }

                    // Either (guid, DependencyFlags flags) or (guid, string minimumVersion), which is hard.
                    if (CtorSecondParamIsString(md, attr))
                    {
                        deps.Add(new DllDependency(depGuid, blob.ReadSerializedString(), Hard: true, IsMinimum: true));
                    }
                    else
                    {
                        var flags = blob.RemainingBytes >= 4 ? blob.ReadInt32() : 1;
                        deps.Add(new DllDependency(depGuid, null, Hard: (flags & 1) != 0, IsMinimum: true));
                    }

                    break;

                case "BepInIncompatibility":
                    if (blob.ReadSerializedString() is { } inc)
                    {
                        incompatible.Add(inc);
                    }

                    break;
            }
        }

        return plugin is { } p ? p with { Dependencies = deps, Incompatibilities = incompatible } : null;
    }

    private static string? AttributeName(MetadataReader md, CustomAttribute attr)
    {
        var parent = attr.Constructor.Kind switch
        {
            HandleKind.MemberReference => md.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent,
            HandleKind.MethodDefinition => md.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor).GetDeclaringType(),
            _ => default(EntityHandle),
        };
        return parent.Kind switch
        {
            HandleKind.TypeReference => md.GetString(md.GetTypeReference((TypeReferenceHandle)parent).Name),
            HandleKind.TypeDefinition => md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)parent).Name),
            _ => null,
        };
    }

    /// <summary>Reads the attribute constructor signature: is its second parameter a string?</summary>
    private static bool CtorSecondParamIsString(MetadataReader md, CustomAttribute attr)
    {
        if (attr.Constructor.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        var sig = md.GetBlobReader(md.GetMemberReference((MemberReferenceHandle)attr.Constructor).Signature);
        sig.ReadSignatureHeader();
        var count = sig.ReadCompressedInteger();
        if (count < 2)
        {
            return false;
        }

        sig.ReadSignatureTypeCode(); // return type (void)
        sig.ReadSignatureTypeCode(); // first parameter (string)
        return sig.ReadSignatureTypeCode() == SignatureTypeCode.String;
    }

    // ---------- server ----------

    private static DllInfo? ReadServerMetadata(MetadataReader md, PEReader pe)
    {
        foreach (var typeHandle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(typeHandle);
            if (!IsModMetadata(md, type))
            {
                continue;
            }

            var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var assemblyVersionFields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var methodHandle in type.GetMethods())
            {
                var method = md.GetMethodDefinition(methodHandle);
                var methodName = md.GetString(method.Name);
                if (method.RelativeVirtualAddress == 0)
                {
                    continue;
                }

                var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes();
                if (il is null)
                {
                    continue;
                }

                if (methodName == ".ctor")
                {
                    foreach (var (field, strings, fromAssembly) in FieldStores(md, il))
                    {
                        if (fromAssembly)
                        {
                            assemblyVersionFields.Add(field);
                        }

                        if (!values.ContainsKey(field) && (strings.Count > 0 || fromAssembly))
                        {
                            values[field] = strings;
                        }
                    }
                }
                else if (methodName.StartsWith("get_", StringComparison.Ordinal))
                {
                    // Expression-bodied overrides: get_Name => "x"
                    var (strings, fromAssembly) = Strings(md, il);
                    var field = methodName[4..];
                    if (fromAssembly)
                    {
                        assemblyVersionFields.Add(field);
                    }

                    if (!values.ContainsKey(field) && (strings.Count > 0 || fromAssembly))
                    {
                        values[field] = strings;
                    }
                }
            }

            string? One(string field) => values.TryGetValue(field, out var s) && s.Count > 0 ? s[^1] : null;
            var name = One("Name");
            var guid = One("ModGuid");
            var author = One("Author");
            // new Version(1, 2, 3) or other non-string forms: the assembly version is the best guess.
            var version = assemblyVersionFields.Contains("Version") ? AssemblyVersion(md) : One("Version") ?? AssemblyVersion(md);
            if (name is null && version is null && guid is null)
            {
                return null;
            }

            return new DllInfo(guid, name, version,
                $"server metadata {guid} \"{name}\" {version}" + (author is null ? "" : $" by {author}"),
                SptVersion: One("SptVersion"),
                Dependencies: ParseDependencies(values.GetValueOrDefault("ModDependencies") ?? []),
                Incompatibilities: values.GetValueOrDefault("Incompatibilities") ?? []);
        }

        return null;
    }

    /// <summary>{ "com.wtt.commonlib", "^3.0.0", "other.guid", ... }: a guid, optionally followed by its range.</summary>
    private static List<DllDependency> ParseDependencies(List<string> strings)
    {
        var deps = new List<DllDependency>();
        foreach (var s in strings)
        {
            if (deps.Count > 0 && deps[^1].Range is null && SemVer.LooksLikeRange(s))
            {
                deps[^1] = deps[^1] with { Range = s };
            }
            else
            {
                deps.Add(new DllDependency(s, null, Hard: true, IsMinimum: false));
            }
        }

        return deps;
    }

    /// <summary>SPT 4.0 mods derive from AbstractModMetadata; SPT 4.1 mods implement IModMetadata.</summary>
    private static bool IsModMetadata(MetadataReader md, TypeDefinition type)
    {
        if (type.BaseType.Kind == HandleKind.TypeReference &&
            md.GetString(md.GetTypeReference((TypeReferenceHandle)type.BaseType).Name) == "AbstractModMetadata")
        {
            return true;
        }

        foreach (var handle in type.GetInterfaceImplementations())
        {
            var iface = md.GetInterfaceImplementation(handle).Interface;
            if (iface.Kind == HandleKind.TypeReference && md.GetString(md.GetTypeReference((TypeReferenceHandle)iface).Name) == "IModMetadata")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// For each store to an auto-property backing field: the strings loaded since the previous store, and
    /// whether the value came from the assembly version (typeof(X).Assembly.GetName().Version).
    /// </summary>
    private static IEnumerable<(string Field, List<string> Strings, bool FromAssembly)> FieldStores(MetadataReader md, byte[] il)
    {
        var strings = new List<string>();
        var ints = new List<int>();
        var fromAssembly = false;
        foreach (var (op, token) in Instructions(il))
        {
            switch (op)
            {
                case 0x72: // ldstr
                    strings.Add(md.GetUserString(MetadataTokens.UserStringHandle(token & 0xFFFFFF)));
                    break;
                case >= 0x16 and <= 0x1E: // ldc.i4.0 .. ldc.i4.8
                    ints.Add(op - 0x16);
                    break;
                case 0x1F or 0x20: // ldc.i4.s, ldc.i4
                    ints.Add(token);
                    break;
                case 0x28 or 0x6F when MemberName(md, token) == "get_Version": // call(virt) AssemblyName.get_Version
                    fromAssembly = true;
                    break;
                case 0x7D: // stfld
                    var field = MemberName(md, token);
                    if (field is not null && field.StartsWith('<') && field.IndexOf('>') is > 1 and var end)
                    {
                        // new Version(2, 1, 2): numbers instead of a string.
                        if (strings.Count == 0 && ints.Count is >= 2 and <= 4 && ints.All(n => n >= 0))
                        {
                            strings.Add(string.Join('.', ints));
                        }

                        yield return (field[1..end], strings, fromAssembly);
                    }

                    strings = [];
                    ints = [];
                    fromAssembly = false;
                    break;
            }
        }
    }

    private static (List<string> Strings, bool FromAssembly) Strings(MetadataReader md, byte[] il)
    {
        var strings = new List<string>();
        var fromAssembly = false;
        foreach (var (op, token) in Instructions(il))
        {
            if (op == 0x72)
            {
                strings.Add(md.GetUserString(MetadataTokens.UserStringHandle(token & 0xFFFFFF)));
            }
            else if (op is 0x28 or 0x6F && MemberName(md, token) == "get_Version")
            {
                fromAssembly = true;
            }
        }

        return (strings, fromAssembly);
    }

    private static string? MemberName(MetadataReader md, int token)
    {
        try
        {
            var handle = MetadataTokens.EntityHandle(token);
            return handle.Kind switch
            {
                HandleKind.FieldDefinition => md.GetString(md.GetFieldDefinition((FieldDefinitionHandle)handle).Name),
                HandleKind.MethodDefinition => md.GetString(md.GetMethodDefinition((MethodDefinitionHandle)handle).Name),
                HandleKind.MemberReference => md.GetString(md.GetMemberReference((MemberReferenceHandle)handle).Name),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException)
        {
            return null;
        }
    }

    // ---------- fallback ----------

    private static string AssemblyVersion(MetadataReader md)
    {
        var v = md.GetAssemblyDefinition().Version;
        return v.Revision > 0 ? v.ToString() : v.ToString(3);
    }

    private static DllInfo? ReadAssemblyVersion(MetadataReader md, string fileName)
    {
        if (!md.IsAssembly)
        {
            return null;
        }

        string? informational = null, product = null;
        foreach (var handle in md.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attr = md.GetCustomAttribute(handle);
            var name = AttributeName(md, attr);
            if (name is not ("AssemblyInformationalVersionAttribute" or "AssemblyProductAttribute"))
            {
                continue;
            }

            var blob = md.GetBlobReader(attr.Value);
            if (blob.ReadUInt16() != 1)
            {
                continue;
            }

            var value = blob.ReadSerializedString();
            if (name == "AssemblyProductAttribute")
            {
                product = value;
            }
            else
            {
                informational = value;
            }
        }

        var assemblyName = md.GetString(md.GetAssemblyDefinition().Name);
        var displayName = string.IsNullOrWhiteSpace(product) ? assemblyName : product;
        var version = informational ?? AssemblyVersion(md);
        return new DllInfo(null, displayName, version, $"file version of {fileName}: {displayName} {version}");
    }

    // ---------- IL walking ----------

    /// <summary>Walks IL, yielding one-byte opcodes with their 4-byte or 1-byte operand (0 when none).</summary>
    private static IEnumerable<(int Op, int Token)> Instructions(byte[] il)
    {
        var i = 0;
        while (i < il.Length)
        {
            int op = il[i++];
            if (op == 0xFE)
            {
                if (i >= il.Length)
                {
                    yield break;
                }

                i += TwoByteOperandSize(il[i++]);
                continue;
            }

            var size = OperandSize(op);
            if (op == 0x45 && i + 4 <= il.Length)
            {
                size = 4 + 4 * BitConverter.ToInt32(il, i); // switch
            }

            var token = size == 4 && i + 4 <= il.Length ? BitConverter.ToInt32(il, i)
                : size == 1 && i < il.Length ? (sbyte)il[i]
                : 0;
            yield return (op, token);
            i += size;
        }
    }

    private static int OperandSize(int op) => op switch
    {
        >= 0x0E and <= 0x13 => 1,  // ldarg.s .. stloc.s
        0x1F => 1,                 // ldc.i4.s
        0x20 or 0x22 => 4,         // ldc.i4, ldc.r4
        0x21 or 0x23 => 8,         // ldc.i8, ldc.r8
        0x27 or 0x28 or 0x29 => 4, // jmp, call, calli
        >= 0x2B and <= 0x37 => 1,  // short branches
        >= 0x38 and <= 0x44 => 4,  // branches
        0x6F or (>= 0x70 and <= 0x75) => 4, // callvirt, cpobj, ldobj, ldstr, newobj, castclass, isinst
        0x79 or (>= 0x7B and <= 0x81) => 4, // unbox, ld/st fields, stobj
        0x8C or 0x8D or 0x8F => 4, // box, newarr, ldelema
        0xA3 or 0xA4 or 0xA5 => 4, // ldelem, stelem, unbox.any
        0xC2 or 0xC6 or 0xD0 => 4, // refanyval, mkrefany, ldtoken
        0xDD => 4,                 // leave
        0xDE => 1,                 // leave.s
        _ => 0,
    };

    private static int TwoByteOperandSize(int op) => op switch
    {
        0x06 or 0x07 or 0x15 or 0x16 or 0x1C => 4, // ldftn, ldvirtftn, initobj, constrained., sizeof
        >= 0x09 and <= 0x0E => 2,                  // ldarg .. stloc
        0x12 or 0x19 => 1,                         // unaligned., no.
        _ => 0,
    };
}
