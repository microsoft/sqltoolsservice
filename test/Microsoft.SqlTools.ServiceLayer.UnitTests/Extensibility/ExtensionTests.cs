//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Collections.Generic;
using System.Composition;
using System.Composition.Hosting;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.SqlTools.Extensibility;
using Microsoft.SqlTools.Hosting;
using Microsoft.SqlTools.LanguageService.Formatter;
using Microsoft.SqlTools.SqlCore.ObjectExplorer.Nodes;
using Microsoft.SqlTools.SqlCore.ObjectExplorer.SmoModel;
using NUnit.Framework;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.Extensibility
{
    public class ExtensionTests
    {

        [Test]
        public void CreateAssemblyStoreShouldFindTypesInAssembly()
        {
            // Given a store for MyExportType
            ExtensionStore store = ExtensionStore.CreateAssemblyStore<MyExportType>(GetType().GetTypeInfo().Assembly);
            // Then should get any export for this type and subtypes
            Assert.AreEqual(2, store.GetExports<MyExportType>().Count());

            // But for a different type, expect throw as the store only contains MyExportType
            Assert.Throws<InvalidCastException>(() => store.GetExports<MyOtherType>().Count());
        }
        
        [Test]
        public void CreateDefaultLoaderShouldFindTypesOnlyInMainAssembly()
        {
            // Given a store created using CreateDefaultLoader
            // Then not should find exports from a different assembly
            ExtensionStore store = ExtensionStore.CreateDefaultLoader<MyExportType>();
            Assert.AreEqual(0, store.GetExports<MyExportType>().Count());

            // And should not find exports that are defined in the ServiceLayer assembly
            store = ExtensionStore.CreateDefaultLoader<ASTNodeFormatterFactory>();
            Assert.That(store.GetExports<ASTNodeFormatterFactory>(), Is.Empty);            
        }

        [Test]
        public void CreateDefaultServiceProviderShouldFindTypesInAllKnownAssemblies()
        {
            // Given a default ExtensionServiceProvider
            // Then we should not find exports from a test assembly
            ExtensionServiceProvider serviceProvider = ExtensionServiceProvider.CreateDefaultServiceProvider();
            Assert.That(serviceProvider.GetServices<MyExportType>(), Is.Empty);

            // But should find exports that are defined in the main assembly            
            Assert.That(serviceProvider.GetServices<ASTNodeFormatterFactory>(), Is.Not.Empty);
        }

        [Test]
        public void DefaultServiceProviderShouldFindSameExportsAsWholeAssemblyComposition()
        {
            // The default provider only hands MEF the types that can export each contract. It must
            // find the same exports as a container built over every type in the same assemblies.
            ExtensionServiceProvider provider = ExtensionServiceProvider.CreateDefaultServiceProvider();
            ExtensionServiceProvider reference = CreateWholeAssemblyProvider(LoadDefaultAssemblies());

            AssertSameExports<IHostedService>(provider, reference);
            AssertSameExports<ASTNodeFormatterFactory>(provider, reference);
            AssertSameExports<ChildFactory>(provider, reference);
            AssertSameExports<SmoQuerier>(provider, reference);
        }

        [Test]
        public void AddAssembliesToConfigurationShouldFindExportsInAddedAssemblies()
        {
            // Given a provider over the product assemblies
            ExtensionServiceProvider provider = ExtensionServiceProvider.CreateDefaultServiceProvider();
            Assert.That(provider.GetServices<MyExportType>(), Is.Empty);

            // When the test assembly is added for MyExportType
            provider.AddAssembliesToConfiguration<MyExportType>(new[] { GetType().GetTypeInfo().Assembly });

            // Then both the attributed export and the subtype found by convention are returned
            Assert.That(
                provider.GetServices<MyExportType>().Select(export => export.GetType()),
                Is.EquivalentTo(new[] { typeof(MyExportType), typeof(MyExportSubType) }));
        }

        private static void AssertSameExports<T>(ExtensionServiceProvider provider, ExtensionServiceProvider reference)
        {
            List<string> expected = reference.GetServices<T>().Select(export => export.GetType().FullName).OrderBy(name => name).ToList();
            List<string> actual = provider.GetServices<T>().Select(export => export.GetType().FullName).OrderBy(name => name).ToList();

            Assert.That(expected, Is.Not.Empty, $"The reference container found no exports of {typeof(T).Name}");
            Assert.That(actual, Is.EqualTo(expected), $"Exports of {typeof(T).Name} differ");
        }

        private static ExtensionServiceProvider CreateWholeAssemblyProvider(IEnumerable<Assembly> assemblies)
        {
            return new ExtensionServiceProvider(conventions => new ContainerConfiguration().WithAssemblies(assemblies, conventions));
        }

        private static List<Assembly> LoadDefaultAssemblies()
        {
            // Same assemblies as ExtensionServiceProvider.CreateDefaultServiceProvider loads
            string[] inclusionList =
            {
                "microsofsqltoolscredentials.dll",
                "microsoft.sqltools.hosting.dll",
                "microsoftsqltoolsservicelayer.dll",
                "microsoft.sqltools.sqlcore.dll",
                "microsoft.sqltools.languageservice.dll"
            };
            string directory = Path.GetDirectoryName(typeof(ExtensionStore).GetTypeInfo().Assembly.Location);
            return Directory.GetFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
                .Where(path => inclusionList.Any(item => path.EndsWith(item, StringComparison.OrdinalIgnoreCase)))
                .Select(Assembly.LoadFrom)
                .ToList();
        }

        // [Test]
        public void CreateStoreForCurrentDirectoryShouldFindExportsInDirectory()
        {
            // Given stores created for types in different assemblies
            ExtensionStore myStore = ExtensionStore.CreateStoreForCurrentDirectory<MyExportType>();
            ExtensionStore querierStore = ExtensionStore.CreateStoreForCurrentDirectory<ASTNodeFormatterFactory>();

            // When I query exports
            // Then exports for all assemblies should be found
            Assert.AreEqual(2, myStore.GetExports<MyExportType>().Count());
            Assert.That(querierStore.GetExports<ASTNodeFormatterFactory>(), Is.Not.Empty);
        }        
    }

    // Note: in order for the MEF lookup to succeed, one class must have 
    [Export(typeof(MyExportType))]
    public class MyExportType
    {

    }
    
    public class MyExportSubType : MyExportType
    {

    }

    public class MyOtherType
    {

    }
}

