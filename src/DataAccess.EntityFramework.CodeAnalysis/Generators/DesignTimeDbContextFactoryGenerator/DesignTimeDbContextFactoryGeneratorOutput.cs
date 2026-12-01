/*
   Copyright 2025-2026 Alexander Stärk

   Licensed under the Apache License, Version 2.0 (the "License");
   you may not use this file except in compliance with the License.
   You may obtain a copy of the License at

       http://www.apache.org/licenses/LICENSE-2.0

   Unless required by applicable law or agreed to in writing, software
   distributed under the License is distributed on an "AS IS" BASIS,
   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
   See the License for the specific language governing permissions and
   limitations under the License.
*/

using Basilisque.CodeAnalysis.Syntax;
using Basilisque.DataAccess.EntityFramework.CodeAnalysis.Generators.DesignTimeServicesAttributeGenerator;
using Basilisque.DataAccess.EntityFramework.CodeAnalysis.Generators.MigrationAssemblyProviderGenerator;
using Basilisque.DependencyInjection.CodeAnalysis.ExtensionSupport.DependencyInjectionGenerator;
using System.Collections.Immutable;

namespace Basilisque.DataAccess.EntityFramework.CodeAnalysis.Generators.DesignTimeDbContextFactoryGenerator;

internal static class DesignTimeDbContextFactoryGeneratorOutput
{
    private static readonly SymbolDisplayFormat _baseDesignTimeFactorySymbolDisplayFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.None);

    private static readonly SymbolDisplayFormat _fullyQualifiedFormatWithoutGlobalNamespace = SymbolDisplayFormat.FullyQualifiedFormat.WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted);

    internal static void OutputImplementations(SourceProductionContext context, ((DesignTimeDbContextFactoryGeneratorInfo GeneratorInfo, BuildPropertyInfo BuildProperties) Input, (string? RootNamespace, string? AssemblyName) DIInfo) data, RegistrationOptions registrationOptions)
    {
        if (!checkPreconditions(registrationOptions))
            return;

        var dbContexts = data.Input.GeneratorInfo.DbContexts;

        var sourceDbContexts = dbContexts.Where(dbContextSymbol => dbContextSymbol.Locations.Any(location => location.IsInSource)).ToImmutableArray();

        if (sourceDbContexts.Length > 0)
        {
            var diExtensionData = (sourceDbContexts, data.DIInfo);
            DependencyInjectionExtensionGeneratorOutput.OutputImplementations(context, diExtensionData, registrationOptions, "BAS_DA_EF_DIExt_DBC", registerExtensionCallback: outputDependencyInjectionExtension);
        }

        if (!data.Input.BuildProperties.IsMigrationAssembly)
            return;

        var baseDesignTimeFactoryFQNames = getActiveDesignTimeFactories(data.Input.GeneratorInfo.DesignTimeFactories, data.Input.BuildProperties.DesignTimeDbContextFactories);

        if (baseDesignTimeFactoryFQNames.Length < 1 || dbContexts.Length < 1)
            return;

        var localContexts = MigrationMappingSelector.GetDeclaredMigrationContexts(data.Input.GeneratorInfo.Assembly, context.CancellationToken);
        var referencedFactories = data.Input.GeneratorInfo.DesignTimeFactories
            .Where(factory => !factory.IsAbstract && factory.Arity == 0 && !factory.Locations.Any(location => location.IsInSource))
            .ToImmutableArray();
        var referencedMigrationContexts = new Dictionary<IAssemblySymbol, HashSet<INamedTypeSymbol>>(SymbolEqualityComparer.Default);
        var targets = ImmutableArray.CreateBuilder<(INamedTypeSymbol Context, string ClassName)>();
        foreach (var dbContext in dbContexts)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!localContexts.Contains(dbContext) && baseDesignTimeFactoryFQNames.All(providerFactory =>
                referencedFactories.Any(factory => handlesContext(factory, providerFactory, dbContext)
                    && hasMigrations(factory.ContainingAssembly, dbContext))))
            {
                continue;
            }

            var className = $"{dbContext.Name}DesignTimeFactory";
            if (referencedFactories.Any(factory => factory.Name == className
                && factory.ContainingNamespace.ToDisplayString() == dbContext.ContainingNamespace.ToDisplayString()))
            {
                className = $"{dbContext.Name}MigrationDesignTimeFactory";
            }

            targets.Add((dbContext, className));
        }

        if (baseDesignTimeFactoryFQNames.Length > 1)
            outputMultipleProviders(registrationOptions, targets.ToImmutable(), baseDesignTimeFactoryFQNames, data.Input.BuildProperties);
        else
            outputSingleProvider(registrationOptions, targets.ToImmutable(), baseDesignTimeFactoryFQNames[0], data.Input.BuildProperties);

        bool hasMigrations(IAssemblySymbol assembly, INamedTypeSymbol dbContext)
        {
            if (!referencedMigrationContexts.TryGetValue(assembly, out var contexts))
            {
                contexts = MigrationMappingSelector.GetDeclaredMigrationContexts(assembly, context.CancellationToken);
                referencedMigrationContexts.Add(assembly, contexts);
            }

            return contexts.Contains(dbContext);
        }
    }

    private static bool handlesContext(INamedTypeSymbol factory, string providerFactory, INamedTypeSymbol dbContext)
    {
        for (var baseType = factory.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            if (baseType.Arity == 1
                && SymbolEqualityComparer.Default.Equals(baseType.TypeArguments[0], dbContext)
                && baseType.ToDisplayString(_baseDesignTimeFactorySymbolDisplayFormat) == providerFactory)
            {
                return true;
            }
        }

        return false;
    }

    private static ImmutableArray<string> getActiveDesignTimeFactories(ImmutableArray<INamedTypeSymbol> designTimeFactories, string[]? designTimeDbContextFactories)
    {
        if (designTimeDbContextFactories is null)
            return [];

        var baseDesignTimeFactoryFQName = designTimeFactories.Select(s => s.ToDisplayString(_baseDesignTimeFactorySymbolDisplayFormat));

        return [.. baseDesignTimeFactoryFQName.Where(f => designTimeDbContextFactories.Contains(f)).OrderBy(s => s)];
    }

    private static void outputSingleProvider(RegistrationOptions registrationOptions, ImmutableArray<(INamedTypeSymbol Context, string ClassName)> targets, string baseDesignTimeFactoryFQName, BuildPropertyInfo buildProperties)
    {
        outputProvider(registrationOptions, targets, (fullQualifiedDbContextName, classInfo) =>
        {
            classInfo.BaseClass = $"{baseDesignTimeFactoryFQName}<{fullQualifiedDbContextName}>";

            addMigrationAssemblyProviderRegistration(classInfo, buildProperties, fullQualifiedDbContextName);
        });
    }

    private static void outputMultipleProviders(RegistrationOptions registrationOptions, ImmutableArray<(INamedTypeSymbol Context, string ClassName)> targets, ImmutableArray<string> baseDesignTimeFactoryFQNames, BuildPropertyInfo buildProperties)
    {
        outputProvider(registrationOptions, targets, (fullQualifiedDbContextName, classInfo) =>
        {
            classInfo.BaseClass = $"global::Basilisque.DataAccess.EntityFramework.Base.Design.BaseDesignTimeDbContextFactory<{fullQualifiedDbContextName}>";

            var m = new MethodInfo(AccessModifier.Public, "sealed override void", "ConfigureProviderServices")
            {
                InheritXmlDoc = true
            };

            m.Parameters.Add(new ParameterInfo(ParameterKind.Ordinary, "global::Microsoft.Extensions.DependencyInjection.IServiceCollection", "services"));
            m.Parameters.Add(new ParameterInfo(ParameterKind.Ordinary, "string[]", "args"));
            m.Parameters.Add(new ParameterInfo(ParameterKind.Ordinary, "bool", "isChildFactory"));

            int i = 0;
            foreach (var baseDesignTimeFactoryFQName in baseDesignTimeFactoryFQNames)
            {
                i++;
                var factoryFieldName = $"_designTimeFactory{i}";

                m.Body.Add($"{factoryFieldName}.ConfigureProviderServices(services, args, isChildFactory: true);");

                classInfo.Fields.Add(new FieldInfo($"{baseDesignTimeFactoryFQName}<{fullQualifiedDbContextName}>", factoryFieldName, $"new()"));
            }

            classInfo.Methods.Add(m);

            addMigrationAssemblyProviderRegistration(classInfo, buildProperties, fullQualifiedDbContextName);
        });
    }

    private static void addMigrationAssemblyProviderRegistration(ClassInfo classInfo, BuildPropertyInfo buildProperties, string contextType)
    {

        var m = new MethodInfo(AccessModifier.Protected, "sealed override void", "ConfigureMigrationAssemblyProvider")
        {
            InheritXmlDoc = true
        };

        m.Parameters.Add(new ParameterInfo(ParameterKind.Ordinary, "global::Microsoft.Extensions.DependencyInjection.IServiceCollection", "services"));
        m.Parameters.Add(new ParameterInfo(ParameterKind.Ordinary, "string[]", "args"));

        // The selected factory owns the target assembly even before its first snapshot exists.
        foreach (var provider in buildProperties.DatabaseProviders)
        {
            var providerLiteral = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(provider, true);
            m.Body.Add($"global::Basilisque.DataAccess.EntityFramework.Base.DependencyInjection.MigrationAssemblyServiceCollectionExtensions.AddMigrationAssembly<global::{contextType}>(services, {providerLiteral}, typeof({classInfo.ClassName}).Assembly);");
        }

        classInfo.Methods.Add(m);
    }

    private static void outputProvider(RegistrationOptions registrationOptions, ImmutableArray<(INamedTypeSymbol Context, string ClassName)> targets, Action<string, ClassInfo> classConfiguration)
    {
        foreach (var (dbContextSymbol, className) in targets)
        {
            var fullQualifiedName = dbContextSymbol.ToDisplayString(_fullyQualifiedFormatWithoutGlobalNamespace);

            var namespaceName = dbContextSymbol.ContainingNamespace.ToDisplayString();

            var compilationName = $"{fullQualifiedName}{className.Substring(dbContextSymbol.Name.Length)}";

            var ci = registrationOptions.CreateCompilationInfo(compilationName, namespaceName);
            ci.EnableNullableContext = true;

            ci.AddNewClassInfo(className, AccessModifier.Public, cl =>
            {
                cl.IsPartial = true;
                cl.InheritXmlDoc = true;

                classConfiguration(fullQualifiedName, cl);

            }).AddToSourceProductionContext();
        }
    }

    private static bool checkPreconditions(RegistrationOptions registrationOptions)
    {
        if (registrationOptions.Language != Language.CSharp)
            throw new System.NotSupportedException($"The language '{registrationOptions.Language}' is currently not supported by this generator.");

        return true;
    }

    private static void outputDependencyInjectionExtension(SourceProductionContext context, CodeLines registrationMethodBody, ImmutableArray<INamedTypeSymbol> implementationParameters)
    {
        foreach (var dbContextSymbol in implementationParameters)
        {
            var fullQualifiedName = dbContextSymbol.ToDisplayString(_fullyQualifiedFormatWithoutGlobalNamespace);
            registrationMethodBody.Add($"services.AddDbContext<global::{fullQualifiedName}>();");
        }
    }
}
