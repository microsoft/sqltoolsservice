//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System;
using System.Collections;
using System.Collections.Generic;
using System.Composition;
using System.Composition.Convention;
using System.Composition.Hosting;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.SqlTools.Utility;

namespace Microsoft.SqlTools.Extensibility
{
    public class ExtensionServiceProvider : RegisteredServiceProvider
    {
        private static readonly string[] defaultInclusionList =
        {
            "microsofsqltoolscredentials.dll",
            "microsoft.sqltools.hosting.dll",
            "microsoftsqltoolsservicelayer.dll",
            "microsoft.sqltools.sqlcore.dll",
            "microsoft.sqltools.languageservice.dll"
        };

        /// <summary>
        /// Builds the container configuration for one contract type. The contract type lets
        /// assembly-based providers hand MEF only the types that can export that contract.
        /// </summary>
        private Func<ConventionBuilder, Type, ContainerConfiguration> config;

        public ExtensionServiceProvider(Func<ConventionBuilder, ContainerConfiguration> config)
        {
            Validate.IsNotNull(nameof(config), config);
            this.config = (conventions, contractType) => config(conventions);
        }

        private ExtensionServiceProvider(Func<ConventionBuilder, Type, ContainerConfiguration> config)
        {
            this.config = config;
        }

        public static ExtensionServiceProvider CreateDefaultServiceProvider(string[] inclusionList = null)
        {
            // only allow loading MEF dependencies from our assemblies until we can
            // better seperate out framework assemblies and extension assemblies
            return CreateFromAssembliesInDirectory(inclusionList ?? defaultInclusionList);
        }

        /// <summary>
        /// Creates a service provider by loading a set of named assemblies, expected to be in the current working directory
        /// </summary>
        /// <param name="inclusionList">full DLL names, as a string enumerable</param>
        /// <returns><see cref="ExtensionServiceProvider"/> instance</returns>
        public static ExtensionServiceProvider CreateFromAssembliesInDirectory(IEnumerable<string> inclusionList)
        {
            string assemblyPath = typeof(ExtensionStore).GetTypeInfo().Assembly.Location;
            string directory = Path.GetDirectoryName(assemblyPath);

            var assemblyPaths = Directory.GetFiles(directory, "*.dll", SearchOption.TopDirectoryOnly);

            List<Assembly> assemblies = new List<Assembly>();
            foreach (var path in assemblyPaths)
            {
                // skip DLL files not in inclusion list
                bool isInList = false;
                foreach (var item in inclusionList)
                {
                    if (path.EndsWith(item, StringComparison.OrdinalIgnoreCase))
                    {
                        isInList = true;
                        break;
                    }
                }

                if (!isInList)
                {
                    continue;
                }

                try
                {
                    assemblies.Add(Assembly.LoadFrom(path));
                }
                catch (Exception)
                {
                    // we expect exceptions trying to scan all DLLs since directory contains native libraries
                }
            }

            return Create(assemblies);
        }

        public static ExtensionServiceProvider Create(IEnumerable<Assembly> assemblies)
        {
            Validate.IsNotNull(nameof(assemblies), assemblies);
            var candidates = new ExportCandidateTypes(assemblies);
            return new ExtensionServiceProvider((conventions, contractType) =>
                new ContainerConfiguration().WithParts(candidates.GetPartTypes(contractType), conventions));
        }

        private ExtensionStore CreateStore(Type contractType)
        {
            var currentConfig = config;
            return new ExtensionStore(contractType, conventions => currentConfig(conventions, contractType));
        }

        public static ExtensionServiceProvider Create(IEnumerable<Type> types)
        {
            Validate.IsNotNull(nameof(types), types);
            return new ExtensionServiceProvider(conventions => new ContainerConfiguration().WithParts(types, conventions));
        }

        protected override IEnumerable<T> GetServicesImpl<T>()
        {
            EnsureExtensionStoreRegistered<T>();
            return base.GetServicesImpl<T>();
        }

        private void EnsureExtensionStoreRegistered<T>()
        {
            if (!services.ContainsKey(typeof(T)))
            {
                ExtensionStore store = CreateStore(typeof(T));
                base.Register<T>(store.GetExports<T>);
            }
        }

        /// <summary>
        /// Merges in new assemblies to the existing container configuration.
        /// </summary>
        /// <typeparam name="T">Type of the service present in the assemblies</typeparam>
        public void AddAssembliesToConfiguration<T>(IEnumerable<Assembly> assemblies)
        {
            Validate.IsNotNull(nameof(assemblies), assemblies);
            var previousConfig = config;
            var candidates = new ExportCandidateTypes(assemblies);
            this.config = (conventions, contractType) =>
            {
                // Chain in the existing configuration function's result, then include additional
                // assemblies
                ContainerConfiguration containerConfig = previousConfig(conventions, contractType);
                return containerConfig.WithParts(candidates.GetPartTypes(contractType), conventions);
            };
            ExtensionStore store = CreateStore(typeof(T));

            // If the service type is already registered, replace the existing registration with the new one
            if (this.services.ContainsKey(typeof(T)))
            {
                this.services[typeof(T)] = store.GetExports<T>;
            }
            else
            {
                base.Register<T>(store.GetExports<T>);
            }
        }

        /// <summary>
        /// Creates a service provider by loading a set of named assemblies, expected to be <paramref name="directory"/>
        /// </summary>
        /// <param name="directory">Directory to search for included assemblies</param>
        /// <param name="inclusionList">full DLL names, case insensitive, of assemblies to include</param>
        /// <returns><see cref="ExtensionServiceProvider"/> instance</returns>
        public static ExtensionServiceProvider CreateFromAssembliesInDirectory(string directory, IList<string> inclusionList)
        {
            Logger.Verbose("Loading service assemblies from ..."+ directory);
            var assemblyPaths = Directory.GetFiles(directory, "*.dll", SearchOption.TopDirectoryOnly);

            List<Assembly> assemblies = LoadAssemblies(directory, inclusionList);
            return Create(assemblies);
        }

        public void AddAssemblies<T>(string directory, IList<string> inclusionList)
        {
            this.AddAssembliesToConfiguration<T>(LoadAssemblies(directory, inclusionList));
        }

        private static List<Assembly> LoadAssemblies(string directory, IList<string> inclusionList)
        {
            Logger.Verbose("Loading service assemblies from ..."+ directory);
            //AssemblyLoadContext context = new AssemblyLoader(directory);
            var assemblyPaths = Directory.GetFiles(directory, "*.dll", SearchOption.TopDirectoryOnly);

            List<Assembly> assemblies = new List<Assembly>();
            foreach (var path in assemblyPaths)
            {
                // skip DLL files not in inclusion list
                bool isInList = false;
                foreach (var item in inclusionList)
                {
                    if (path.EndsWith(item, StringComparison.OrdinalIgnoreCase))
                    {
                        isInList = true;
                        break;
                    }
                }

                if (!isInList)
                {
                    continue;
                }

                try
                {
                    Logger.Verbose("Loading service assembly: " + path);
                    assemblies.Add(Assembly.LoadFrom(path));
                    Logger.Verbose("Loaded service assembly: " + path);
                }
                catch (Exception ex)
                {
                    // we expect exceptions trying to scan all DLLs since directory contains native libraries
                    Logger.Error(ex);
                }
            }
            return assemblies;
        }

    }

    /// <summary>
    /// The types of a set of assemblies that MEF could use as parts for a contract.
    /// </summary>
    /// <remarks>
    /// Each <see cref="ExtensionStore"/> builds its own container for one contract type, and the only
    /// convention it adds exports types derived from that contract. Handing MEF whole assemblies makes
    /// it run its convention and attribute discovery over every type in them (thousands) to find a
    /// handful of parts, which was one of the largest costs of starting the service host. In such a
    /// container the only exports are that convention's and those declared with [Export] attributes,
    /// so the types that can matter are the ones assignable to the contract and the ones with an
    /// export attribute (which another part might import). The assemblies' types are listed once and
    /// reused for every contract.
    /// </remarks>
    internal sealed class ExportCandidateTypes
    {
        private readonly Lazy<IReadOnlyList<Type>> types;
        private readonly Lazy<IReadOnlyList<Type>> attributedExports;

        public ExportCandidateTypes(IEnumerable<Assembly> assemblies)
        {
            List<Assembly> assemblyList = assemblies.ToList();
            types = new Lazy<IReadOnlyList<Type>>(
                () => assemblyList.SelectMany(assembly => assembly.DefinedTypes).Select(typeInfo => typeInfo.AsType()).ToList());
            attributedExports = new Lazy<IReadOnlyList<Type>>(
                () => types.Value.Where(type => type.IsDefined(typeof(ExportAttribute), inherit: false)).ToList());
        }

        /// <summary>
        /// Returns the types that could take part in a container for <paramref name="contractType"/>:
        /// the contract type, the types assignable to it and the types with an export attribute.
        /// MEF's convention and attribute rules still decide which of them are parts.
        /// </summary>
        public IEnumerable<Type> GetPartTypes(Type contractType)
        {
            return types.Value.Where(contractType.IsAssignableFrom).Union(attributedExports.Value).ToList();
        }
    }

    /// <summary>
    /// A store for MEF exports of a specific type. Provides basic wrapper functionality around MEF to standarize how
    /// we lookup types and return to callers.
    /// </summary>
    public class ExtensionStore
    {
        private CompositionHost host;
        private IList exports;
        private Type contractType;

        /// <summary>
        /// Initializes the store with a type to lookup exports of, and a function that configures the
        /// lookup parameters.
        /// </summary>
        /// <param name="contractType">Type to use as a base for all extensions being looked up</param>
        /// <param name="configure">Function that returns the configuration to be used</param>
        public ExtensionStore(Type contractType, Func<ConventionBuilder, ContainerConfiguration> configure)
        {
            Validate.IsNotNull(nameof(contractType), contractType);
            Validate.IsNotNull(nameof(configure), configure);
            this.contractType = contractType;
            ConventionBuilder builder = GetExportBuilder();
            ContainerConfiguration config = configure(builder);
            host = config.CreateContainer();
        }

        /// <summary>
        /// Loads extensions from the current assembly
        /// </summary>
        /// <returns>ExtensionStore</returns>
        public static ExtensionStore CreateDefaultLoader<T>()
        {
            return CreateAssemblyStore<T>(typeof(ExtensionStore).GetTypeInfo().Assembly);
        }

        public static ExtensionStore CreateAssemblyStore<T>(Assembly assembly)
        {
            Validate.IsNotNull(nameof(assembly), assembly);
            return new ExtensionStore(typeof(T), (conventions) =>
                new ContainerConfiguration().WithAssembly(assembly, conventions));
        }

        public static ExtensionStore CreateStoreForCurrentDirectory<T>()
        {
            string assemblyPath = typeof(ExtensionStore).GetTypeInfo().Assembly.Location;
            string directory = Path.GetDirectoryName(assemblyPath);
            return new ExtensionStore(typeof(T), (conventions) =>
                new ContainerConfiguration().WithAssembliesInPath(directory, conventions));
        }

        public IEnumerable<T> GetExports<T>()
        {
            if (!typeof(T).IsAssignableFrom(contractType))
            {
                throw new InvalidCastException($"Cannot get exports of type '{typeof(T)}' from a store for contract type '{contractType}'");
            }

            exports ??= host.GetExports(contractType).ToList();
            return exports.Cast<T>();
        }

        private ConventionBuilder GetExportBuilder()
        {
            // Define exports as matching a parent type, export as that parent type
            var builder = new ConventionBuilder();
            builder.ForTypesDerivedFrom(contractType).Export(exportConventionBuilder => exportConventionBuilder.AsContractType(contractType));
            return builder;
        }
    }

    public static class ContainerConfigurationExtensions
    {
        public static ContainerConfiguration WithAssembliesInPath(this ContainerConfiguration configuration, string path, SearchOption searchOption = SearchOption.TopDirectoryOnly)
        {
            return WithAssembliesInPath(configuration, path, null, searchOption);
        }

        public static ContainerConfiguration WithAssembliesInPath(this ContainerConfiguration configuration, string path, AttributedModelProvider conventions, SearchOption searchOption = SearchOption.TopDirectoryOnly)
        {
            var assemblyPaths = Directory.GetFiles(path, "*.dll", SearchOption.TopDirectoryOnly);        
            var assemblies = assemblyPaths
                .Select(path => Assembly.LoadFrom(path))
                .ToList();

            configuration = configuration.WithAssemblies(assemblies, conventions);

            return configuration;
        }
    }
}
