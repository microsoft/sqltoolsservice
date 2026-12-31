//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.SqlTools.Extensibility;
using Microsoft.SqlTools.Hosting;
using Microsoft.SqlTools.LanguageService.Formatter;
using Microsoft.SqlTools.ResourceProvider;
using Microsoft.SqlTools.ResourceProvider.Core;
using Microsoft.SqlTools.ResourceProvider.Core.Authentication;
using Microsoft.SqlTools.ResourceProvider.Core.Extensibility;
using Microsoft.SqlTools.ResourceProvider.DefaultImpl;
using Microsoft.SqlTools.SqlCore.ObjectExplorer.Nodes;
using Microsoft.SqlTools.SqlCore.ObjectExplorer.SmoModel;
using NUnit.Framework;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.Extensibility
{
    /// <summary>
    /// Services are listed in code instead of being discovered, so a new type that is missing from its list would
    /// silently not work. These tests compare each list with the types in the assemblies.
    /// </summary>
    public class ServiceRegistrationTests
    {
        [Test]
        public void EveryHostedServiceIsRegistered()
        {
            AssertRegistered(
                FindTypes<IHostedService>(typeof(HostLoader), typeof(SmoQuerier), typeof(ASTNodeFormatterFactory)),
                HostLoader.CreateServiceProvider().GetServices<IHostedService>());
        }

        [Test]
        public void EveryChildFactoryIsRegistered()
        {
            // SmoChildFactoryBase is a concrete base class, not a factory for a node type
            AssertRegistered(
                FindTypes<ChildFactory>(typeof(SmoQuerier)).Where(type => type != typeof(SmoChildFactoryBase)),
                HostLoader.CreateServiceProvider().GetServices<ChildFactory>());
        }

        [Test]
        public void EveryQuerierIsRegistered()
        {
            AssertRegistered(
                FindTypes<SmoQuerier>(typeof(SmoQuerier)),
                HostLoader.CreateServiceProvider().GetServices<SmoQuerier>());
        }

        [Test]
        public void EveryFormatterFactoryIsRegistered()
        {
            Type[] factoryTypes = FindTypes<ASTNodeFormatterFactory>(typeof(ASTNodeFormatterFactory)).ToArray();
            Assert.That(factoryTypes, Is.Not.Empty);
            foreach (Type type in factoryTypes)
            {
                var expected = (ASTNodeFormatterFactory)Activator.CreateInstance(type, nonPublic: true);
                Assert.That(ASTNodeFormatterFactories.FindFactory(expected.SupportedNodeType), Is.TypeOf(type));
            }
        }

        [Test]
        public void EveryResourceProviderServiceIsRegistered()
        {
            RegisteredServiceProvider provider = ResourceProviderHostLoader.CreateServiceProvider();
            Type[] assemblies = [typeof(ResourceProviderHostLoader), typeof(IServerDiscoveryProvider), typeof(AzureResourceManager)];

            AssertRegistered(FindTypes<IHostedService>(assemblies), provider.GetServices<IHostedService>());
            AssertRegistered(
                FindTypes<IExportable>(assemblies),
                provider.GetServices<IAzureAuthenticationManager>().Cast<object>()
                    .Concat(provider.GetServices<IAzureResourceManager>())
                    .Concat(provider.GetServices<IServerDiscoveryProvider>())
                    .Concat(provider.GetServices<IDatabaseDiscoveryProvider>()));
        }

        private static IEnumerable<Type> FindTypes<T>(params Type[] typesInAssemblies) =>
            typesInAssemblies
                .SelectMany(type => type.Assembly.GetTypes())
                .Where(type => typeof(T).IsAssignableFrom(type) && type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters);

        private static void AssertRegistered(IEnumerable<Type> expected, IEnumerable<object> services)
        {
            Assert.That(expected, Is.Not.Empty);
            Assert.That(services.Select(service => service.GetType()), Is.EquivalentTo(expected));
        }
    }
}
