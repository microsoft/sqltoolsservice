//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlTools.LanguageService.Connection;

namespace Microsoft.SqlTools.ServiceLayer.Connection
{
    /// <summary>Validates the audience and authority before an Entra provider acquires a SQL login token.</summary>
    internal sealed class SqlLoginAuthenticationProvider(SqlAuthenticationProvider inner) : SqlAuthenticationProvider
    {
        internal static void Register(SqlAuthenticationProvider? interactiveProvider)
        {
            // Direct STS callers can select any of these methods in a raw connection string.
            SqlAuthenticationMethod[] methods = [
                SqlAuthenticationMethod.ActiveDirectoryInteractive,
                SqlAuthenticationMethod.ActiveDirectoryDefault,
                SqlAuthenticationMethod.ActiveDirectoryServicePrincipal,
                SqlAuthenticationMethod.ActiveDirectoryIntegrated,
                SqlAuthenticationMethod.ActiveDirectoryPassword,
                SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow,
                SqlAuthenticationMethod.ActiveDirectoryManagedIdentity,
                SqlAuthenticationMethod.ActiveDirectoryMSI,
                SqlAuthenticationMethod.ActiveDirectoryWorkloadIdentity
            ];
            foreach (var method in methods)
            {
                var provider = method == SqlAuthenticationMethod.ActiveDirectoryInteractive && interactiveProvider != null
                    ? interactiveProvider
                    : GetProvider(method);
                if (provider != null && provider is not SqlLoginAuthenticationProvider &&
                    !SetProvider(method, new SqlLoginAuthenticationProvider(provider)))
                {
                    throw new InvalidOperationException($"Could not register SQL token audience validation for {method}.");
                }
            }
        }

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
            var policy = SqlTokenAudience.FromEnvironment();
            policy.Resolve(resource, parameters.ServerName, out _);
            if (!policy.IsTrustedAuthority(parameters.Authority))
            {
                throw new InvalidOperationException("The Entra authority does not match the configured SQL cloud.");
            }
            return inner.AcquireTokenAsync(parameters);
        }
    }
}
