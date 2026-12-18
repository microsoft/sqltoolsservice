//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System;
using Microsoft.SqlTools.Extensibility;
using Microsoft.SqlTools.SqlCore.ObjectExplorer.Nodes;

namespace Microsoft.SqlTools.SqlCore.ObjectExplorer.SmoModel
{
    /// <summary>
    /// Registers the services that Object Explorer nodes look up when they are expanded.
    /// </summary>
    public static class ObjectExplorerServices
    {
        /// <summary>
        /// Registers the child factories and queriers generated from the node definitions. They are created when the
        /// first node is expanded.
        /// </summary>
        /// <returns>The provider, to simplify fluent declarations</returns>
        public static RegisteredServiceProvider RegisterObjectExplorerServices(this RegisteredServiceProvider provider)
        {
            var childFactories = new Lazy<ChildFactory[]>(SmoChildFactories.CreateAll);
            var queriers = new Lazy<SmoQuerier[]>(SmoQueriers.CreateAll);
            return provider
                .Register<ChildFactory>(() => childFactories.Value)
                .Register<SmoQuerier>(() => queriers.Value);
        }
    }
}
