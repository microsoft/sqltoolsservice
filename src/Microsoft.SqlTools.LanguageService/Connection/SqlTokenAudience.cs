//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System;
using System.Text.RegularExpressions;

namespace Microsoft.SqlTools.LanguageService.Connection
{
    /// <summary>Resolves a SQL login challenge against client-selected connection and cloud settings.</summary>
    internal sealed class SqlTokenAudience
    {
        private static readonly Regex TcpDataSource = new(
            @"\A(?:tcp:)?(?<host>[a-z0-9-]+(?:\.[a-z0-9-]+)+)\.?(?:,\s*[0-9]{1,5})?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Keep the built-in domains in sync with getSqlLoginResource in vscode-mssql.
        private static readonly Regex DataverseDomain = new(
            @"\A(?:crm[0-9]*\.dynamics\.com|crm\.microsoftdynamics\.(?:us|de)|crm\.appsplatform\.us|crm\.dynamics\.cn)\z");

        private readonly string sqlResource;
        private readonly string? dataverseSuffix;

        public SqlTokenAudience(string sqlResource, string? dataverseSuffix)
        {
            this.sqlResource = sqlResource;
            this.dataverseSuffix = dataverseSuffix?.Trim('.');
        }

        public static SqlTokenAudience FromEnvironment() => new(
            Environment.GetEnvironmentVariable("MSSQL_ENTRA_SQL_RESOURCE") ?? "https://database.windows.net/",
            Environment.GetEnvironmentVariable("MSSQL_ENTRA_DATAVERSE_DNS_SUFFIX"));

        public string Resolve(string requested, string? dataSource, out string? dataverseHost)
        {
            if (string.IsNullOrWhiteSpace(requested))
            {
                throw new ArgumentException(SR.SqlTokenAudienceMissing, nameof(requested));
            }

            dataverseHost = GetDataverseHost(dataSource);
            string expected = dataverseHost == null ? sqlResource : $"https://{dataverseHost}/";
            if (!Uri.TryCreate(expected, UriKind.Absolute, out var configured) ||
                (configured.Scheme != Uri.UriSchemeHttps && configured.Scheme != "api") ||
                configured.Host.Length == 0 || configured.UserInfo.Length != 0 ||
                configured.Query.Length != 0 || configured.Fragment.Length != 0)
            {
                throw new InvalidOperationException(SR.SqlTokenAudienceUnconfigured);
            }

            if (!Matches(requested, expected))
            {
                throw new InvalidOperationException(SR.SqlTokenAudienceMismatch);
            }
            return expected;
        }

        internal string? GetDataverseHost(string? dataSource)
        {
            // Use the data source selected by the caller. The organization is part of the Dataverse audience.
            var target = TcpDataSource.Match(dataSource?.Trim() ?? string.Empty);
            if (!target.Success)
            {
                return null;
            }
            string host = target.Groups["host"].Value.ToLowerInvariant();
            string domain = host.Substring(host.IndexOf('.') + 1);
            return DataverseDomain.IsMatch(domain) || string.Equals(domain, dataverseSuffix, StringComparison.OrdinalIgnoreCase)
                ? host : null;
        }

        private static bool Matches(string requested, string expected)
        {
            // Compare scheme/host without case, but preserve resource path case. Do not normalize the
            // server's input as a URL: user info, escaped characters and dot segments must not become aliases.
            string candidate = requested.EndsWith("/", StringComparison.Ordinal) ? requested.Substring(0, requested.Length - 1) : requested;
            string target = expected.EndsWith("/", StringComparison.Ordinal) ? expected.Substring(0, expected.Length - 1) : expected;
            int path = target.IndexOf('/', target.IndexOf("://", StringComparison.Ordinal) + 3);
            if (path < 0)
            {
                return target.Equals(candidate, StringComparison.OrdinalIgnoreCase);
            }
            return candidate.Length == target.Length &&
                string.Compare(candidate, 0, target, 0, path, StringComparison.OrdinalIgnoreCase) == 0 &&
                string.CompareOrdinal(candidate, path, target, path, target.Length - path) == 0;
        }
    }
}
