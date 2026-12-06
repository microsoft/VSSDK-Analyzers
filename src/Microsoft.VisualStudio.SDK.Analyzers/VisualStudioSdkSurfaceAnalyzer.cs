// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Microsoft.VisualStudio.SDK.Analyzers;

/// <summary>
/// Reports Visual Studio API references outside the SDK package surface provided to the analyzer.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class VisualStudioSdkSurfaceAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// The diagnostic ID for references outside the provided Visual Studio SDK surface.
    /// </summary>
    public const string Id = "VSSDK013";

    /// <summary>
    /// The diagnostic ID for unsupported reflection on Visual Studio APIs.
    /// </summary>
    public const string ReflectionTypeNameId = "VSSDK014";

    private const string SurfaceMetadataKey = "build_metadata.AdditionalFiles.VsSdkSurface";

    private static readonly DiagnosticDescriptor Descriptor = new(
        id: Id,
        title: "Avoid APIs outside the Visual Studio SDK surface",
        messageFormat: "Avoid Visual Studio API '{0}' from assembly '{1}', which is outside the referenced SDK package surface",
        description: "Use Visual Studio APIs included in the SDK package surface referenced by the project.",
        helpLinkUri: Utils.GetHelpLink(Id),
        category: "Reliability",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor ReflectionDescriptor = new(
        id: ReflectionTypeNameId,
        title: "Avoid unsupported reflection on Visual Studio APIs",
        messageFormat: "Avoid unsupported reflection on Visual Studio API '{0}'",
        description: "Avoid reflection on Visual Studio assemblies and types outside the referenced SDK package surface and on non-public SDK members.",
        helpLinkUri: Utils.GetHelpLink(ReflectionTypeNameId),
        category: "Reliability",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly ImmutableArray<DiagnosticDescriptor> ReusableSupportedDiagnostics =
        ImmutableArray.Create(Descriptor, ReflectionDescriptor);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ReusableSupportedDiagnostics;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze);
        context.RegisterCompilationStartAction(start =>
        {
            ImmutableHashSet<string> allowedAssemblies = ReadSurfaceAssemblies(start.Options, start.CancellationToken);
            if (allowedAssemblies.Count == 0)
            {
                return;
            }

            INamedTypeSymbol? typeSymbol = start.Compilation.GetTypeByMetadataName("System.Type");
            INamedTypeSymbol? assemblySymbol = start.Compilation.GetTypeByMetadataName("System.Reflection.Assembly");
            INamedTypeSymbol? bindingFlagsSymbol = start.Compilation.GetTypeByMetadataName("System.Reflection.BindingFlags");
            start.RegisterSyntaxNodeAction(
                syntaxContext => AnalyzeName(syntaxContext, allowedAssemblies),
                SyntaxKind.IdentifierName,
                SyntaxKind.GenericName);
            start.RegisterOperationAction(
                operationContext => AnalyzeInvocation((IInvocationOperation)operationContext.Operation, operationContext, allowedAssemblies, typeSymbol, assemblySymbol, bindingFlagsSymbol),
                OperationKind.Invocation);
        });
    }

    private static ImmutableHashSet<string> ReadSurfaceAssemblies(AnalyzerOptions options, System.Threading.CancellationToken cancellationToken)
    {
        ImmutableHashSet<string>.Builder assemblies = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AdditionalText file in options.AdditionalFiles)
        {
            AnalyzerConfigOptions fileOptions = options.AnalyzerConfigOptionsProvider.GetOptions(file);
            if (!fileOptions.TryGetValue(SurfaceMetadataKey, out string? surfaceName) ||
                string.IsNullOrWhiteSpace(surfaceName))
            {
                continue;
            }

            Microsoft.CodeAnalysis.Text.SourceText? text = file.GetText(cancellationToken);
            if (text is null)
            {
                continue;
            }

            foreach (Microsoft.CodeAnalysis.Text.TextLine line in text.Lines)
            {
                string assemblyName = line.ToString().Trim();
                if (assemblyName.Length > 0 && !assemblyName.StartsWith("#", StringComparison.Ordinal))
                {
                    assemblies.Add(assemblyName);
                }
            }
        }

        return assemblies.ToImmutable();
    }

    private static void AnalyzeName(SyntaxNodeAnalysisContext context, ImmutableHashSet<string> allowedAssemblies)
    {
        ISymbol? symbol = context.SemanticModel.GetSymbolInfo(context.Node, context.CancellationToken).Symbol;
        if (symbol is null && context.Node is IdentifierNameSyntax identifierName)
        {
            symbol = context.SemanticModel.GetAliasInfo(identifierName, context.CancellationToken);
        }

        if (symbol is IAliasSymbol alias)
        {
            symbol = alias.Target;
        }

        IAssemblySymbol? containingAssembly = symbol?.ContainingAssembly;
        if (symbol is null or INamespaceSymbol ||
            containingAssembly is null ||
            SymbolEqualityComparer.Default.Equals(containingAssembly, context.Compilation.Assembly) ||
            !IsVisualStudioNamespace(symbol.ContainingNamespace) ||
            allowedAssemblies.Contains(containingAssembly.Identity.Name))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            Descriptor,
            context.Node.GetLocation(),
            symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            containingAssembly.Identity.Name));
    }

    private static bool IsVisualStudioNamespace(INamespaceSymbol containingNamespace)
    {
        for (INamespaceSymbol? current = containingNamespace; current is { IsGlobalNamespace: false }; current = current.ContainingNamespace)
        {
            if (current.Name == "VisualStudio" &&
                current.ContainingNamespace is { Name: "Microsoft", ContainingNamespace.IsGlobalNamespace: true })
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeInvocation(
        IInvocationOperation invocation,
        OperationAnalysisContext context,
        ImmutableHashSet<string> allowedAssemblies,
        INamedTypeSymbol? typeSymbol,
        INamedTypeSymbol? assemblySymbol,
        INamedTypeSymbol? bindingFlagsSymbol)
    {
        IMethodSymbol method = invocation.TargetMethod;
        if (TryGetFirstStringArgument(invocation, out IArgumentOperation? stringArgument, out string? stringValue))
        {
            if (IsTypeNameLookup(method, typeSymbol, assemblySymbol))
            {
                bool ignoreCase = invocation.Arguments.Any(argument =>
                    argument.Parameter?.Name == "ignoreCase" &&
                    argument.Value.ConstantValue is { HasValue: true, Value: true });
                if (NamesTypeOutsideSurface(stringValue, context.Compilation, allowedAssemblies, ignoreCase))
                {
                    context.ReportDiagnostic(Diagnostic.Create(ReflectionDescriptor, stringArgument.Value.Syntax.GetLocation(), stringValue));
                }
            }
            else if (IsAssemblyLoad(method, assemblySymbol) && NamesAssemblyOutsideSurface(stringValue, method.Name, context.Compilation.Assembly, allowedAssemblies))
            {
                context.ReportDiagnostic(Diagnostic.Create(ReflectionDescriptor, stringArgument.Value.Syntax.GetLocation(), stringValue));
            }
        }

        if (!IsReflectionMemberLookup(method, typeSymbol) ||
            !HasNonPublicFlag(invocation, bindingFlagsSymbol) ||
            !TryGetReflectedType(invocation.Instance, out ITypeSymbol? reflectedType) ||
            !IsVisualStudioSdkType(reflectedType, context.Compilation.Assembly, allowedAssemblies))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            ReflectionDescriptor,
            invocation.Syntax.GetLocation(),
            reflectedType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)));
    }

    private static bool TryGetFirstStringArgument(
        IInvocationOperation invocation,
        [NotNullWhen(true)] out IArgumentOperation? stringArgument,
        [NotNullWhen(true)] out string? stringValue)
    {
        stringArgument = null;
        stringValue = null;
        IArgumentOperation? firstArgument = invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 0);
        if (firstArgument?.Value.ConstantValue is { HasValue: true, Value: string value })
        {
            stringArgument = firstArgument;
            stringValue = value;
            return true;
        }

        return false;
    }

    private static bool IsTypeNameLookup(IMethodSymbol method, INamedTypeSymbol? typeSymbol, INamedTypeSymbol? assemblySymbol)
    {
        return method.Name == "GetType" &&
            (SymbolEqualityComparer.Default.Equals(method.ContainingType, typeSymbol) ||
             SymbolEqualityComparer.Default.Equals(method.ContainingType, assemblySymbol));
    }

    private static bool IsAssemblyLoad(IMethodSymbol method, INamedTypeSymbol? assemblySymbol)
    {
        return SymbolEqualityComparer.Default.Equals(method.ContainingType, assemblySymbol) &&
            method.Name.StartsWith("Load", StringComparison.Ordinal);
    }

    private static bool IsReflectionMemberLookup(IMethodSymbol method, INamedTypeSymbol? typeSymbol)
    {
        if (!SymbolEqualityComparer.Default.Equals(method.ContainingType, typeSymbol))
        {
            return false;
        }

        return method.Name is "GetMethod" or "GetMethods" or "GetProperty" or "GetProperties" or
            "GetField" or "GetFields" or "GetMember" or "GetMembers" or "GetConstructor" or "GetConstructors" or
            "GetEvent" or "GetEvents" or "GetNestedType" or "GetNestedTypes" or "FindMembers" or "InvokeMember";
    }

    private static bool HasNonPublicFlag(IInvocationOperation invocation, INamedTypeSymbol? bindingFlagsSymbol)
    {
        foreach (IArgumentOperation argument in invocation.Arguments)
        {
            if (bindingFlagsSymbol is null || !SymbolEqualityComparer.Default.Equals(argument.Parameter?.Type, bindingFlagsSymbol))
            {
                continue;
            }

            object? constantValue = argument.Value.ConstantValue.HasValue ? argument.Value.ConstantValue.Value : null;
            if ((constantValue is int integerFlags && (integerFlags & (int)BindingFlags.NonPublic) != 0) ||
                (constantValue is BindingFlags flags && (flags & BindingFlags.NonPublic) != 0))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetReflectedType(IOperation? instance, [NotNullWhen(true)] out ITypeSymbol? reflectedType)
    {
        while (instance is IConversionOperation conversion)
        {
            instance = conversion.Operand;
        }

        if (instance is ITypeOfOperation typeOf)
        {
            reflectedType = typeOf.TypeOperand;
            return true;
        }

        reflectedType = null;
        return false;
    }

    private static bool IsVisualStudioSdkType(
        ITypeSymbol type,
        IAssemblySymbol sourceAssembly,
        ImmutableHashSet<string> allowedAssemblies)
    {
        return type is INamedTypeSymbol &&
            type.ContainingAssembly is IAssemblySymbol containingAssembly &&
            !SymbolEqualityComparer.Default.Equals(containingAssembly, sourceAssembly) &&
            allowedAssemblies.Contains(containingAssembly.Identity.Name);
    }

    private static bool NamesTypeOutsideSurface(
        string value,
        Compilation compilation,
        ImmutableHashSet<string> allowedAssemblies,
        bool ignoreCase)
    {
        int assemblySeparator = FindTopLevelComma(value);
        string typeName = (assemblySeparator < 0 ? value : value.Substring(0, assemblySeparator)).Trim();
        int argumentsStart = typeName.IndexOf('[');
        int typeNameEnd = typeName.IndexOfAny(new[] { '[', '*', '&' });
        string metadataName = typeNameEnd < 0 ? typeName : typeName.Substring(0, typeNameEnd);
        bool isVisualStudioType = metadataName.StartsWith(
            "Microsoft.VisualStudio.",
            ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (assemblySeparator >= 0)
        {
            string assemblyDisplayName = value.Substring(assemblySeparator + 1).Trim();
            string assemblyName = assemblyDisplayName.Split(',')[0].Trim();
            if ((isVisualStudioType || IsVisualStudioAssembly(assemblyName)) &&
                !string.Equals(assemblyName, compilation.Assembly.Identity.Name, StringComparison.OrdinalIgnoreCase) &&
                !allowedAssemblies.Contains(assemblyName))
            {
                return true;
            }
        }
        else if (isVisualStudioType)
        {
            INamedTypeSymbol? type = compilation.GetTypeByMetadataName(metadataName);
            if (type is null && ignoreCase)
            {
                type = GetTypeByMetadataNameIgnoringCase(compilation, metadataName);
            }

            if (type is not null &&
                !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly) &&
                !allowedAssemblies.Contains(type.ContainingAssembly.Identity.Name))
            {
                return true;
            }
        }

        if (argumentsStart >= 0)
        {
            int argumentsEnd = FindClosingBracket(typeName, argumentsStart);
            if (argumentsEnd >= 0)
            {
                string arguments = typeName.Substring(argumentsStart + 1, argumentsEnd - argumentsStart - 1);
                while (arguments.Length > 0)
                {
                    int separator = FindTopLevelComma(arguments);
                    string argument = (separator < 0 ? arguments : arguments.Substring(0, separator)).Trim();
                    if (argument.StartsWith("[", StringComparison.Ordinal) && argument.EndsWith("]", StringComparison.Ordinal))
                    {
                        // Assembly-qualified generic arguments have their own brackets around assembly metadata.
                        argument = argument.Substring(1, argument.Length - 2);
                    }

                    if (NamesTypeOutsideSurface(argument, compilation, allowedAssemblies, ignoreCase))
                    {
                        return true;
                    }

                    arguments = separator < 0 ? string.Empty : arguments.Substring(separator + 1);
                }
            }
        }

        return false;
    }

    private static INamedTypeSymbol? GetTypeByMetadataNameIgnoringCase(Compilation compilation, string metadataName)
    {
        string[] nestedNames = metadataName.Split('+');
        int lastDot = nestedNames[0].LastIndexOf('.');
        string[] namespaceNames = lastDot < 0 ? Array.Empty<string>() : nestedNames[0].Substring(0, lastDot).Split('.');
        nestedNames[0] = nestedNames[0].Substring(lastDot + 1);
        INamedTypeSymbol? result = null;
        foreach (IAssemblySymbol assembly in compilation.SourceModule.ReferencedAssemblySymbols.Add(compilation.Assembly))
        {
            System.Collections.Generic.IEnumerable<INamespaceSymbol> namespaces = new[] { assembly.GlobalNamespace };
            foreach (string namespaceName in namespaceNames)
            {
                namespaces = namespaces.SelectMany(n => n.GetNamespaceMembers())
                    .Where(n => string.Equals(n.Name, namespaceName, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }

            System.Collections.Generic.IEnumerable<INamedTypeSymbol> types = namespaces.SelectMany(n => n.GetTypeMembers())
                .Where(t => string.Equals(t.MetadataName, nestedNames[0], StringComparison.OrdinalIgnoreCase));
            for (int i = 1; i < nestedNames.Length; i++)
            {
                string nestedName = nestedNames[i];
                types = types.SelectMany(t => t.GetTypeMembers())
                    .Where(t => string.Equals(t.MetadataName, nestedName, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }

            foreach (INamedTypeSymbol type in types)
            {
                if (result is not null && !SymbolEqualityComparer.Default.Equals(result, type))
                {
                    return null;
                }

                result = type;
            }
        }

        return result;
    }

    private static int FindClosingBracket(string value, int openingBracket)
    {
        int depth = 0;
        for (int i = openingBracket; i < value.Length; i++)
        {
            if (value[i] == '\\')
            {
                i++;
            }
            else if (value[i] == '[')
            {
                depth++;
            }
            else if (value[i] == ']' && --depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindTopLevelComma(string value)
    {
        int bracketDepth = 0;
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\')
            {
                i++;
            }
            else if (value[i] == '[')
            {
                bracketDepth++;
            }
            else if (value[i] == ']')
            {
                bracketDepth--;
            }
            else if (value[i] == ',' && bracketDepth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool NamesAssemblyOutsideSurface(string value, string methodName, IAssemblySymbol sourceAssembly, ImmutableHashSet<string> allowedAssemblies)
    {
        string assemblyName = value.Trim();
        bool isPath = methodName.EndsWith("From", StringComparison.Ordinal) || methodName == "LoadFile";
        int identitySeparator = isPath ? -1 : assemblyName.IndexOf(',');
        if (identitySeparator >= 0)
        {
            assemblyName = assemblyName.Substring(0, identitySeparator).Trim();
        }

        int separator = assemblyName.LastIndexOfAny(new[] { '\\', '/' });
        if (separator >= 0)
        {
            assemblyName = assemblyName.Substring(separator + 1);
        }

        if (assemblyName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            assemblyName = Path.GetFileNameWithoutExtension(assemblyName);
        }

        return IsVisualStudioAssembly(assemblyName) &&
            !string.Equals(assemblyName, sourceAssembly.Identity.Name, StringComparison.OrdinalIgnoreCase) &&
            !allowedAssemblies.Contains(assemblyName);
    }

    private static bool IsVisualStudioAssembly(string assemblyName) =>
        assemblyName.StartsWith("Microsoft.VisualStudio.", StringComparison.OrdinalIgnoreCase);
}
