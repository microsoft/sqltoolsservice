//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System;
using Microsoft.Data.SqlClient;
using Microsoft.SqlTools.Sts2.Abstractions;
using Microsoft.SqlTools.Sts2.Contracts;

namespace Microsoft.SqlTools.Sts2.Drivers.SqlClient
{
    /// <summary>
    /// Builds secret-bearing SqlClient provider state inside the driver boundary
    /// (server-free and directly unit-testable through InternalsVisibleTo).
    /// </summary>
    internal static class SqlClientConnectionString
    {
        /// <summary>Builds the connection string and returns the optional access token to attach.</summary>
        internal static (string ConnectionString, string? AccessToken) Build(ConnectionOpenRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);

            var builder = new SqlConnectionStringBuilder
            {
                DataSource = request.Server,
                InitialCatalog = request.Database ?? string.Empty,
                ApplicationName = request.ApplicationName ?? "sts2",
                ConnectTimeout = request.ConnectTimeoutMs > 0
                    ? ToProviderSeconds(request.ConnectTimeoutMs)
                    : ToProviderSeconds(Sts2Defaults.ConnectTimeoutMs),
            };

            ApplyOptions(builder, request);

            string? accessToken = null;
            switch (request.Auth.Kind)
            {
                case "sqlLogin":
                    builder.UserID = request.Auth.User ?? string.Empty;
                    builder.Password = request.Auth.Secret ?? string.Empty;
                    break;
                case "accessToken":
                    // Static access tokens must not participate in SqlClient pools: a
                    // physical connection can otherwise be reused after the token's
                    // authentication context has expired or changed.
                    builder.Pooling = false;
                    accessToken = request.Auth.Secret; // attached to SqlConnection.AccessToken
                    break;
                case "integrated":
                    builder.IntegratedSecurity = true;
                    break;
                case "entraDefault":
                    // The machine's identity can change (for example with `az login`), and a
                    // pooled connection would keep the earlier one.
                    builder.Pooling = false;
                    builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryDefault;
                    if (!string.IsNullOrEmpty(request.Auth.User))
                    {
                        builder.UserID = request.Auth.User; // user-assigned managed identity
                    }
                    break;
                case "entraServicePrincipal":
                    builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryServicePrincipal;
                    builder.UserID = request.Auth.User ?? string.Empty;
                    builder.Password = request.Auth.Secret ?? string.Empty;
                    break;
                default:
                    throw new DbDriverException(Sts2ErrorCodes.InvalidRequest, "Unsupported auth kind: " + request.Auth.Kind);
            }

            return (builder.ConnectionString, accessToken);
        }

        private static void ApplyOptions(SqlConnectionStringBuilder builder, ConnectionOpenRequest request)
        {
            if (request.Options.TryGetValue("encrypt", out string? encrypt))
            {
                builder.Encrypt = encrypt.Trim().ToLowerInvariant() switch
                {
                    "strict" => SqlConnectionEncryptOption.Strict,
                    "true" or "mandatory" => SqlConnectionEncryptOption.Mandatory,
                    "false" or "optional" => SqlConnectionEncryptOption.Optional,
                    _ => throw new DbDriverException(
                        Sts2ErrorCodes.InvalidRequest,
                        "Unsupported encrypt option."),
                };
            }
            if (request.Options.TryGetValue("trustServerCertificate", out string? trust))
            {
                builder.TrustServerCertificate = trust.Trim().ToLowerInvariant() switch
                {
                    "true" => true,
                    "false" => false,
                    _ => throw new DbDriverException(
                        Sts2ErrorCodes.InvalidRequest,
                        "Unsupported trustServerCertificate option."),
                };
            }
        }

        internal static int ToProviderSeconds(int milliseconds) =>
            checked((int)(((long)Math.Max(1, milliseconds) + 999) / 1000));
    }
}
