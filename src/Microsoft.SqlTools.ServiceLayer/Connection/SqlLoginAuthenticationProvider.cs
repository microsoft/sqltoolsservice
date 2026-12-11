//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Microsoft.SqlTools.ServiceLayer.Connection
{
    /// <summary>Validates login audiences before handing a SQL connection to an interactive provider.</summary>
    internal sealed class SqlLoginAuthenticationProvider(SqlAuthenticationProvider inner) : SqlAuthenticationProvider
    {
        public override bool IsSupported(SqlAuthenticationMethod method) => inner.IsSupported(method);

        public override void BeforeLoad(SqlAuthenticationMethod method) => inner.BeforeLoad(method);

        public override void BeforeUnload(SqlAuthenticationMethod method) => inner.BeforeUnload(method);

        public override Task<SqlAuthenticationToken> AcquireTokenAsync(SqlAuthenticationParameters parameters)
        {
            // Both the driver and the STS MSAL provider accept a resource or a .default scope.
            const string defaultScope = "/.default";
            string resource = parameters.Resource;
            if (resource.EndsWith(defaultScope, StringComparison.Ordinal))
            {
                resource = resource[..^defaultScope.Length];
            }
            SqlTokenAudience.FromEnvironment().Resolve(resource, parameters.ServerName, out _);
            return inner.AcquireTokenAsync(parameters);
        }
    }
}
