using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;

namespace RoslynMcp.Roslyn.Services;

/// <summary>A comparable fact. <paramref name="IsText"/> marks literal text, which may legitimately spell the renamed name.</summary>
/// <param name="Operand">
/// What an instruction refers to. It is kept beside <paramref name="Text"/> so the decoded string is shared, not
/// copied into a new one at every use.
/// </param>
internal readonly record struct RenameFact(string Text, bool IsText = false, string? Operand = null);

/// <summary>
/// Describes an emitted assembly without any definition name: definitions are identified by their position in an
/// order derived from the source declarations, so two images differ only when the compiled program differs.
/// Custom attributes are left out; the caller compares them as symbols.
/// </summary>
internal sealed class RenameImageFingerprint : IDisposable
{
    private const string AnonymousTemplatePrefix = "<>f__AnonymousType";

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(code => code.Value);

    private readonly PEReader _pe;
    private readonly MetadataReader _reader;
    private readonly string _prefix;
    private readonly List<TypeDefinitionHandle> _types = [];
    private readonly Dictionary<EntityHandle, string> _ids = [];
    private readonly Dictionary<(string Namespace, string Name), TypeDefinitionHandle> _topLevel = [];
    private readonly Dictionary<string, TypeDefinitionHandle> _typesById = new(StringComparer.Ordinal);
    // A handle is decoded once, and a type's members are indexed once, however many instructions use them.
    private readonly Dictionary<EntityHandle, string> _tokens = [];
    private readonly Dictionary<TypeDefinitionHandle, Dictionary<(bool IsField, string Name, string Signature), string>>
        _members = [];
    private IReadOnlyDictionary<string, RenameImageFingerprint> _references =
        new Dictionary<string, RenameImageFingerprint>();

    /// <param name="prefix">Identifies the project; stable across the two sides of a comparison.</param>
    /// <param name="sourceTypeOrder">Metadata names of the top-level source types in declaration order.</param>
    internal RenameImageFingerprint(
        MemoryStream image, string prefix, IReadOnlyList<(string Namespace, string Name)> sourceTypeOrder)
    {
        image.Position = 0;
        _pe = new PEReader(image);
        _reader = _pe.GetMetadataReader();
        _prefix = prefix;

        var order = new Dictionary<(string, string), int>();
        foreach (var name in sourceTypeOrder) order.TryAdd(name, order.Count);
        var topLevel = _reader.TypeDefinitions
            .Where(handle => _reader.GetTypeDefinition(handle).GetDeclaringType().IsNil)
            .OrderBy(handle => order.GetValueOrDefault(NameOf(handle), int.MaxValue))
            .ToList();
        foreach (var handle in topLevel)
        {
            _topLevel.TryAdd(NameOf(handle), handle);
            Add(handle);
        }
    }

    public void Dispose() => _pe.Dispose();

    private void Add(TypeDefinitionHandle handle)
    {
        var id = $"{_prefix}:T{_types.Count}";
        _types.Add(handle);
        _ids[handle] = id;
        _typesById[id] = handle;
        var type = _reader.GetTypeDefinition(handle);
        var index = 0;
        foreach (var field in type.GetFields()) _ids[field] = $"{id}.F{index++}";
        index = 0;
        foreach (var method in type.GetMethods()) _ids[method] = $"{id}.M{index++}";
        foreach (var nested in type.GetNestedTypes()) Add(nested);
    }

    private (string Namespace, string Name) NameOf(TypeDefinitionHandle handle)
    {
        var type = _reader.GetTypeDefinition(handle);
        return (_reader.GetString(type.Namespace), _reader.GetString(type.Name));
    }

    /// <param name="references">Images of the projects this one references, by assembly name.</param>
    internal List<RenameFact> Read(
        IReadOnlyDictionary<string, RenameImageFingerprint> references, CancellationToken ct)
    {
        _references = references;
        var facts = new List<RenameFact>();
        var entryPoint = _pe.PEHeaders.CorHeader!.EntryPointTokenOrRelativeVirtualAddress;
        if (entryPoint != 0) facts.Add(new("entry " + Token(MetadataTokens.EntityHandle(entryPoint))));

        foreach (var handle in _types)
        {
            ct.ThrowIfCancellationRequested();
            var type = _reader.GetTypeDefinition(handle);
            // Anonymous type templates are generated from the member names; their use sites are still compared.
            if (_reader.GetString(type.Name).StartsWith(AnonymousTemplatePrefix, StringComparison.Ordinal)) continue;

            var layout = type.GetLayout();
            facts.Add(new($"type {Token(handle)} {type.Attributes} base={Token(type.BaseType)} " +
                $"in={Token(type.GetDeclaringType())} layout={layout.PackingSize}/{layout.Size}"));
            foreach (var implementation in type.GetInterfaceImplementations())
                facts.Add(new("interface " + Token(_reader.GetInterfaceImplementation(implementation).Interface)));
            GenericParameters(type.GetGenericParameters(), facts);
            foreach (var field in type.GetFields()) Field(field, facts);
            foreach (var method in type.GetMethods()) Method(method, facts);
            foreach (var implementation in type.GetMethodImplementations())
            {
                var row = _reader.GetMethodImplementation(implementation);
                facts.Add(new($"implements {Token(row.MethodBody)} {Token(row.MethodDeclaration)}"));
            }
        }
        return facts;
    }

    private void GenericParameters(GenericParameterHandleCollection handles, List<RenameFact> facts)
    {
        foreach (var handle in handles)
        {
            var parameter = _reader.GetGenericParameter(handle);
            var constraints = parameter.GetConstraints()
                .Select(constraint => Token(_reader.GetGenericParameterConstraint(constraint).Type));
            facts.Add(new($"generic {parameter.Index} {parameter.Attributes} {string.Join(",", constraints)}"));
        }
    }

    private void Field(FieldDefinitionHandle handle, List<RenameFact> facts)
    {
        var field = _reader.GetFieldDefinition(handle);
        var signature = field.DecodeSignature(new SignatureNames(this), null);
        facts.Add(new($"field {Token(handle)} {field.Attributes} {signature} offset={field.GetOffset()}"));
        Constant(field.GetDefaultValue(), facts);
        Marshalling(field.GetMarshallingDescriptor(), facts);
        var address = field.GetRelativeVirtualAddress();
        if (address == 0) return;
        var data = _pe.GetSectionData(address).GetContent(0, MappedSize(field));
        facts.Add(new("data " + Convert.ToHexString(data.AsSpan())));
    }

    private int MappedSize(FieldDefinition field)
    {
        var blob = _reader.GetBlobReader(field.Signature);
        blob.ReadSignatureHeader();
        switch (blob.ReadSignatureTypeCode())
        {
            case SignatureTypeCode.Boolean or SignatureTypeCode.SByte or SignatureTypeCode.Byte: return 1;
            case SignatureTypeCode.Char or SignatureTypeCode.Int16 or SignatureTypeCode.UInt16: return 2;
            case SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 or SignatureTypeCode.Single: return 4;
            case SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 or SignatureTypeCode.Double: return 8;
            default:
                var owner = field.DecodeSignature(new SignatureNames(this), null);
                return _reader.GetTypeDefinition(_typesById[owner]).GetLayout().Size;
        }
    }

    private void Method(MethodDefinitionHandle handle, List<RenameFact> facts)
    {
        var method = _reader.GetMethodDefinition(handle);
        facts.Add(new($"method {Token(handle)} {method.Attributes} {method.ImplAttributes} " +
            Describe(method.DecodeSignature(new SignatureNames(this), null))));
        GenericParameters(method.GetGenericParameters(), facts);
        foreach (var parameterHandle in method.GetParameters())
        {
            var parameter = _reader.GetParameter(parameterHandle);
            facts.Add(new($"parameter {parameter.SequenceNumber} {parameter.Attributes}"));
            Constant(parameter.GetDefaultValue(), facts);
            Marshalling(parameter.GetMarshallingDescriptor(), facts);
        }

        var import = method.GetImport();
        if (!import.Module.IsNil)
        {
            facts.Add(new($"import {import.Attributes} {_reader.GetString(import.Name)} " +
                _reader.GetString(_reader.GetModuleReference(import.Module).Name)));
        }

        if (method.RelativeVirtualAddress != 0) Body(_pe.GetMethodBody(method.RelativeVirtualAddress), facts);
    }

    private void Body(MethodBodyBlock body, List<RenameFact> facts)
    {
        facts.Add(new($"body {body.MaxStack} {body.LocalVariablesInitialized}"));
        if (!body.LocalSignature.IsNil)
        {
            var locals = _reader.GetStandaloneSignature(body.LocalSignature)
                .DecodeLocalSignature(new SignatureNames(this), null);
            facts.Add(new("locals " + string.Join(",", locals)));
        }
        foreach (var region in body.ExceptionRegions)
        {
            var handler = region.Kind == ExceptionRegionKind.Catch ? Token(region.CatchType) : $"{region.FilterOffset}";
            facts.Add(new($"region {region.Kind} {region.TryOffset} {region.TryLength} " +
                $"{region.HandlerOffset} {region.HandlerLength} {handler}"));
        }

        var il = body.GetILReader();
        while (il.RemainingBytes > 0)
        {
            int value = il.ReadByte();
            if (value == 0xFE) value = 0xFE00 | il.ReadByte();
            var code = OpCodesByValue[unchecked((short)value)];
            switch (code.OperandType)
            {
                case OperandType.InlineNone:
                    facts.Add(new(code.Name!));
                    break;
                case OperandType.InlineString:
                    facts.Add(new(_reader.GetUserString(MetadataTokens.UserStringHandle(il.ReadInt32() & 0xFFFFFF)), IsText: true));
                    break;
                case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok:
                    facts.Add(new(code.Name!, Operand: Token(MetadataTokens.EntityHandle(il.ReadInt32()))));
                    break;
                case OperandType.InlineSig:
                    var signature = _reader.GetStandaloneSignature((StandaloneSignatureHandle)MetadataTokens.EntityHandle(il.ReadInt32()));
                    facts.Add(new(code.Name!,
                        Operand: Describe(signature.DecodeMethodSignature(new SignatureNames(this), null))));
                    break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    facts.Add(new($"{code.Name} {il.ReadByte()}"));
                    break;
                case OperandType.InlineVar:
                    facts.Add(new($"{code.Name} {il.ReadUInt16()}"));
                    break;
                case OperandType.InlineI8 or OperandType.InlineR:
                    facts.Add(new($"{code.Name} {il.ReadInt64()}"));
                    break;
                case OperandType.InlineSwitch:
                    var count = il.ReadInt32();
                    var targets = new int[count];
                    for (var index = 0; index < count; index++) targets[index] = il.ReadInt32();
                    facts.Add(new($"{code.Name} {string.Join(",", targets)}"));
                    break;
                default:
                    facts.Add(new($"{code.Name} {il.ReadInt32()}"));
                    break;
            }
        }
    }

    private void Constant(ConstantHandle handle, List<RenameFact> facts)
    {
        if (handle.IsNil) return;
        var constant = _reader.GetConstant(handle);
        var blob = _reader.GetBlobReader(constant.Value);
        facts.Add(constant.TypeCode == ConstantTypeCode.String
            ? new(blob.ReadUTF16(blob.Length), IsText: true)
            : new($"constant {constant.TypeCode} {Convert.ToHexString(_reader.GetBlobBytes(constant.Value))}"));
    }

    private void Marshalling(BlobHandle handle, List<RenameFact> facts)
    {
        if (!handle.IsNil) facts.Add(new("marshal " + Convert.ToHexString(_reader.GetBlobBytes(handle))));
    }

    private static string Describe(MethodSignature<string> signature) =>
        $"{signature.Header.RawValue}`{signature.GenericParameterCount}/{signature.RequiredParameterCount} " +
        $"{signature.ReturnType}({string.Join(",", signature.ParameterTypes)})";

    private string Token(EntityHandle handle)
    {
        if (handle.IsNil) return "-";
        if (!_tokens.TryGetValue(handle, out var token)) _tokens[handle] = token = Decode(handle);
        return token;
    }

    private string Decode(EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition or HandleKind.MethodDefinition or HandleKind.FieldDefinition:
                return _ids[handle];
            case HandleKind.TypeReference:
                return TypeReference((TypeReferenceHandle)handle);
            case HandleKind.TypeSpecification:
                return _reader.GetTypeSpecification((TypeSpecificationHandle)handle)
                    .DecodeSignature(new SignatureNames(this), null);
            case HandleKind.MethodSpecification:
                var specification = _reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                return Token(specification.Method) + "<" +
                    string.Join(",", specification.DecodeSignature(new SignatureNames(this), null)) + ">";
            case HandleKind.MemberReference:
                return MemberReference((MemberReferenceHandle)handle);
            default:
                return handle.Kind.ToString();
        }
    }

    private string TypeReference(TypeReferenceHandle handle)
    {
        var type = _reader.GetTypeReference(handle);
        var name = _reader.GetString(type.Name);
        var space = _reader.GetString(type.Namespace);
        if (type.ResolutionScope.Kind == HandleKind.TypeReference)
        {
            var owner = TypeReference((TypeReferenceHandle)type.ResolutionScope);
            foreach (var image in _references.Values)
            {
                if (!image._typesById.TryGetValue(owner, out var enclosing)) continue;
                foreach (var nested in image._reader.GetTypeDefinition(enclosing).GetNestedTypes())
                    if (image.NameOf(nested).Name == name) return image._ids[nested];
            }
            return owner + "+" + name;
        }

        var scope = type.ResolutionScope.Kind == HandleKind.AssemblyReference
            ? _reader.GetString(_reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name)
            : string.Empty;
        return _references.TryGetValue(scope, out var referenced)
            && referenced._topLevel.TryGetValue((space, name), out var definition)
                ? referenced._ids[definition]
                : $"[{scope}]{space}.{name}";
    }

    // A member of another compared project is identified by its definition, matched on name and signature.
    private string MemberReference(MemberReferenceHandle handle)
    {
        var member = _reader.GetMemberReference(handle);
        var parent = Token(member.Parent);
        var name = _reader.GetString(member.Name);
        var isField = member.GetKind() == MemberReferenceKind.Field;
        var signature = isField
            ? member.DecodeFieldSignature(new SignatureNames(this), null)
            : Describe(member.DecodeMethodSignature(new SignatureNames(this), null));
        var instantiation = parent.IndexOf('<', StringComparison.Ordinal);
        var owner = instantiation > 0 && parent.Contains(':', StringComparison.Ordinal) ? parent[..instantiation] : parent;

        foreach (var image in _references.Values.Append(this))
        {
            if (!image._typesById.TryGetValue(owner, out var type)) continue;
            if (image.Members(type).TryGetValue((isField, name, signature), out var id)) return parent + "/" + id;
        }
        return $"{parent}::{name} {signature}";
    }

    private Dictionary<(bool IsField, string Name, string Signature), string> Members(TypeDefinitionHandle handle)
    {
        if (_members.TryGetValue(handle, out var members)) return members;
        members = [];
        var type = _reader.GetTypeDefinition(handle);
        foreach (var candidate in type.GetFields())
        {
            var field = _reader.GetFieldDefinition(candidate);
            var signature = field.DecodeSignature(new SignatureNames(this), null);
            members.TryAdd((true, _reader.GetString(field.Name), signature), _ids[candidate]);
        }
        foreach (var candidate in type.GetMethods())
        {
            var method = _reader.GetMethodDefinition(candidate);
            var signature = Describe(method.DecodeSignature(new SignatureNames(this), null));
            members.TryAdd((false, _reader.GetString(method.Name), signature), _ids[candidate]);
        }
        _members[handle] = members;
        return members;
    }

    private sealed class SignatureNames(RenameImageFingerprint image) : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => image.Token(handle);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => image.Token(handle);
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => image.Token(handle);
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetArrayType(string elementType, ArrayShape shape) =>
            $"{elementType}[{shape.Rank};{string.Join(",", shape.Sizes)};{string.Join(",", shape.LowerBounds)}]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPinnedType(string elementType) => elementType + " pinned";
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
            genericType + "<" + string.Join(",", typeArguments) + ">";
        public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;
        public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) =>
            $"{unmodifiedType} mod{(isRequired ? "req" : "opt")} {modifier}";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fn " + Describe(signature);
    }
}
