//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlTools.Hosting.Protocol;
using Microsoft.SqlTools.LanguageService.Connection.Contracts;
using Microsoft.SqlTools.ServiceLayer.Connection;
using Microsoft.SqlTools.ServiceLayer.Profiler;
using Moq;
using NUnit.Framework;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.Profiler
{
    /// <summary>
    /// Unit tests for <see cref="XEventAuthenticationProvider"/>.
    ///
    /// These cover the routing logic introduced to keep the query profiler working in
    /// "request MFA token from client" (VS Code account-based) mode, where XELite's internal
    /// <see cref="SqlConnection"/> would otherwise have no way to authenticate to Azure SQL.
    /// </summary>
    public class XEventAuthenticationProviderTests
    {
        [SetUp]
        public void Setup() => XEventAuthenticationProvider.ClearForTests();

        [TearDown]
        public void TearDown() => XEventAuthenticationProvider.ClearForTests();

        [Test]
        public void IsSupported_only_supports_ActiveDirectoryInteractive()
        {
            var provider = new XEventAuthenticationProvider();
            Assert.Multiple(() =>
            {
                Assert.That(provider.IsSupported(SqlAuthenticationMethod.ActiveDirectoryInteractive), Is.True);
                Assert.That(provider.IsSupported(SqlAuthenticationMethod.ActiveDirectoryDefault), Is.False);
                Assert.That(provider.IsSupported(SqlAuthenticationMethod.ActiveDirectoryPassword), Is.False);
                Assert.That(provider.IsSupported(SqlAuthenticationMethod.SqlPassword), Is.False);
                Assert.That(provider.IsSupported(SqlAuthenticationMethod.NotSpecified), Is.False);
            });
        }

        [TestCase("https://login.microsoftonline.com/tenant-123", "tenant-123")]
        [TestCase("https://login.microsoftonline.com/consumers", "consumers")]
        [TestCase("https://login.windows.net/contoso.onmicrosoft.com", "contoso.onmicrosoft.com")]
        [TestCase("", "")]
        [TestCase(null, "")]
        public void ExtractTenantFromAuthority_returns_segment_after_last_slash(string authority, string expected)
        {
            Assert.That(XEventAuthenticationProvider.ExtractTenantFromAuthority(authority), Is.EqualTo(expected));
        }

        [Test]
        public async Task Register_then_AcquireTokenAsync_returns_token_for_matching_account_and_tenant()
        {
            var expectedToken = "tok-" + Guid.NewGuid();
            var expectedExpiry = DateTimeOffset.UtcNow.AddHours(1);

            XEventAuthenticationProvider.Register(
                accountId: "acct-1",
                tenantId: "tenant-1",
                dataSource: "test-server",
                fetcher: _ => Task.FromResult((expectedToken, expectedExpiry)));

            var provider = new XEventAuthenticationProvider();
            var parameters = CreateParameters(userId: "acct-1", authority: "https://login.microsoftonline.com/tenant-1");

            var result = await provider.AcquireTokenAsync(parameters);

            Assert.Multiple(() =>
            {
                Assert.That(result.AccessToken, Is.EqualTo(expectedToken));
                Assert.That(result.ExpiresOn, Is.EqualTo(expectedExpiry));
            });
        }

        [Test]
        public async Task AcquireTokenAsync_falls_back_to_any_fetcher_for_matching_account_when_tenant_differs()
        {
            // Registration carries a tenant, but the SqlClient-provided Authority specifies a different
            // one. The provider should fall back to any registration matching the account id so that
            // tenant-only mismatches don't break profiling.
            XEventAuthenticationProvider.Register(
                accountId: "acct-1",
                tenantId: "tenant-A",
                dataSource: "test-server",
                fetcher: _ => Task.FromResult(("tok-A", DateTimeOffset.UtcNow.AddHours(1))));

            var provider = new XEventAuthenticationProvider();
            var parameters = CreateParameters(userId: "acct-1", authority: "https://login.microsoftonline.com/tenant-B");

            var result = await provider.AcquireTokenAsync(parameters);
            Assert.That(result.AccessToken, Is.EqualTo("tok-A"));
        }

        [Test]
        public void AcquireTokenAsync_throws_when_no_fetcher_registered_for_account()
        {
            XEventAuthenticationProvider.Register(
                accountId: "acct-1",
                tenantId: "tenant-1",
                dataSource: "test-server",
                fetcher: _ => Task.FromResult(("tok-1", DateTimeOffset.UtcNow.AddHours(1))));

            var provider = new XEventAuthenticationProvider();
            var parameters = CreateParameters(userId: "unknown-account", authority: "https://login.microsoftonline.com/tenant-1");

            Assert.ThrowsAsync<InvalidOperationException>(() => provider.AcquireTokenAsync(parameters));
        }

        [Test]
        public void Register_ignores_empty_account_id_and_null_fetcher()
        {
            // None of these should add an entry that AcquireTokenAsync could later resolve.
            XEventAuthenticationProvider.Register(
                accountId: "",
                tenantId: "tenant-1",
                dataSource: "test-server",
                fetcher: _ => Task.FromResult(("tok", DateTimeOffset.UtcNow)));

            XEventAuthenticationProvider.Register(
                accountId: "acct-1",
                tenantId: "tenant-1",
                dataSource: "test-server",
                fetcher: null);

            var provider = new XEventAuthenticationProvider();
            var parameters = CreateParameters(userId: "acct-1", authority: "https://login.microsoftonline.com/tenant-1");

            Assert.ThrowsAsync<InvalidOperationException>(() => provider.AcquireTokenAsync(parameters));
        }

        [Test]
        public async Task Register_replaces_existing_fetcher_for_same_account_and_tenant()
        {
            XEventAuthenticationProvider.Register(
                accountId: "acct-1",
                tenantId: "tenant-1",
                dataSource: "test-server",
                fetcher: _ => Task.FromResult(("old-token", DateTimeOffset.UtcNow.AddHours(1))));

            XEventAuthenticationProvider.Register(
                accountId: "acct-1",
                tenantId: "tenant-1",
                dataSource: "test-server",
                fetcher: _ => Task.FromResult(("new-token", DateTimeOffset.UtcNow.AddHours(2))));

            var provider = new XEventAuthenticationProvider();
            var parameters = CreateParameters(userId: "acct-1", authority: "https://login.microsoftonline.com/tenant-1");

            var result = await provider.AcquireTokenAsync(parameters);
            Assert.That(result.AccessToken, Is.EqualTo("new-token"));
        }

        [Test]
        public void AuthenticationProvidersRejectUnexpectedResourceBeforeFetching()
        {
            var parameters = CreateParameters("acct-1", "https://login.microsoftonline.com/tenant-1", "https://other.crm.dynamics.com/");
            XEventAuthenticationProvider.Register("acct-1", "tenant-1", "test-server", _ => throw new AssertionException("Unexpected token fetch"));
            Assert.ThrowsAsync<InvalidOperationException>(() => new XEventAuthenticationProvider().AcquireTokenAsync(parameters));

            var inner = new Mock<SqlAuthenticationProvider>(MockBehavior.Strict);
            var provider = new SqlLoginAuthenticationProvider(inner.Object);
            Assert.Throws<InvalidOperationException>(() => { _ = provider.AcquireTokenAsync(parameters); });
            inner.VerifyNoOtherCalls();
        }

        [TestCase("")]
        [TestCase("https://other.example/tenant")]
        [TestCase("https://login.microsoftonline.com.example/tenant")]
        [TestCase("https://login.microsoftonline.us/tenant")]
        [TestCase("http://login.microsoftonline.com/tenant")]
        [TestCase("https://login.microsoftonline.com:8443/tenant")]
        [TestCase("https://user@login.microsoftonline.com/tenant")]
        [TestCase("https://login.microsoftonline.com/")]
        [TestCase("https://login.microsoftonline.com/tenant/extra")]
        [TestCase("https://login.microsoftonline.com/tenant?query")]
        [TestCase("https://login.microsoftonline.com/tenant#fragment")]
        public void SqlLoginRejectsInvalidAuthorityBeforeFetching(string authority)
        {
            var parameters = CreateParameters("user", authority);
            var inner = new Mock<SqlAuthenticationProvider>(MockBehavior.Strict);
            var provider = new SqlLoginAuthenticationProvider(inner.Object);
            Assert.Throws<InvalidOperationException>(() => { _ = provider.AcquireTokenAsync(parameters); });
            inner.VerifyNoOtherCalls();
        }

        [TestCase("https://database.windows.net/")]
        [TestCase("https://database.windows.net/.default")]
        [TestCase("https://database.windows.net//.default")]
        public async Task InteractiveProviderPreservesApprovedSqlClientScopes(string resource)
        {
            var parameters = CreateParameters("acct-1", "https://login.microsoftonline.com/tenant-1", resource);
            var inner = new Mock<SqlAuthenticationProvider>(MockBehavior.Strict);
            inner.Setup(p => p.AcquireTokenAsync(parameters))
                .ReturnsAsync(new SqlAuthenticationToken("sql-token", DateTimeOffset.UtcNow.AddHours(1)));
            var result = await new SqlLoginAuthenticationProvider(inner.Object).AcquireTokenAsync(parameters);
            Assert.That(result.AccessToken, Is.EqualTo("sql-token"));
        }

        [Test]
        public async Task RegisterKeepsFetchersSeparateForTheSameAccountOnDifferentServers()
        {
            XEventAuthenticationProvider.Register("acct-1", "tenant-1", "first-server", _ => Task.FromResult(("first", DateTimeOffset.MaxValue)));
            XEventAuthenticationProvider.Register("acct-1", "tenant-1", "other-server", _ => Task.FromResult(("other", DateTimeOffset.MaxValue)));
            var parameters = CreateParameters("acct-1", "https://login.microsoftonline.com/tenant-1", server: "FIRST-SERVER");
            var result = await new XEventAuthenticationProvider().AcquireTokenAsync(parameters);
            Assert.That(result.AccessToken, Is.EqualTo("first"));
        }

        [Test]
        public async Task XELiteRegistersTheConfiguredPrimaryWhenAFailoverPartnerIsPresent()
        {
            var info = new ConnectionInfo(null, "test://profiler", new ConnectionDetails
            {
                AuthenticationType = Microsoft.SqlTools.Utility.SqlConstants.AzureMFA,
                AccountId = "acct-1",
                TenantId = "tenant-1",
            })
            {
                AzureTokenFetcher = _ => Task.FromResult(("sql-token", DateTimeOffset.MaxValue))
            };
            var builder = new SqlConnectionStringBuilder(ProfilerService.BuildXELiteConnectionString(
                "Data Source=tcp:primary,1433;Failover Partner=partner;Initial Catalog=db", info));
            Assert.That(builder.FailoverPartner, Is.EqualTo("partner"));
            Assert.That(builder.DataSource, Is.EqualTo("tcp:primary,1433"));
            var provider = new XEventAuthenticationProvider();
            const string authority = "https://login.microsoftonline.com/tenant-1";
            var approved = CreateParameters(builder.UserID, authority, server: builder.DataSource);
            Assert.That((await provider.AcquireTokenAsync(approved)).AccessToken, Is.EqualTo("sql-token"));
            var other = CreateParameters(builder.UserID, authority, server: builder.FailoverPartner);
            Assert.ThrowsAsync<InvalidOperationException>(() => provider.AcquireTokenAsync(other));
        }

        [Test, NonParallelizable]
        public async Task StandaloneInitializationValidatesBeforeInvokingEachEntraProvider()
        {
            var methods = Enum.GetValues<SqlAuthenticationMethod>().Distinct()
                .Where(method => method is not (SqlAuthenticationMethod.NotSpecified or SqlAuthenticationMethod.SqlPassword));
            var previous = methods.ToDictionary(method => method, SqlAuthenticationProvider.GetProvider);
            var inner = new Mock<SqlAuthenticationProvider>();
            inner.Setup(p => p.IsSupported(It.IsAny<SqlAuthenticationMethod>())).Returns(true);
            inner.Setup(p => p.AcquireTokenAsync(It.IsAny<SqlAuthenticationParameters>()))
                .ReturnsAsync(new SqlAuthenticationToken("sql-token", DateTimeOffset.UtcNow.AddHours(1)));
            try
            {
                foreach (var method in previous.Keys)
                {
                    Assert.That(SqlAuthenticationProvider.SetProvider(method, inner.Object), Is.True);
                }
                new ConnectionService().InitializeService(Mock.Of<IProtocolEndpoint>(), null);
                foreach (var method in previous.Keys)
                {
                    var provider = SqlAuthenticationProvider.GetProvider(method);
                    var rejected = CreateParameters("user", "https://login.microsoftonline.com/tenant", "https://other.example/", method: method);
                    Assert.Throws<InvalidOperationException>(() => { _ = provider.AcquireTokenAsync(rejected); }, method.ToString());
                    inner.Verify(p => p.AcquireTokenAsync(rejected), Times.Never);

                    var wrongAuthority = CreateParameters("user", "https://other.example/tenant", method: method);
                    Assert.Throws<InvalidOperationException>(() => { _ = provider.AcquireTokenAsync(wrongAuthority); }, method.ToString());
                    inner.Verify(p => p.AcquireTokenAsync(wrongAuthority), Times.Never);

                    var approved = CreateParameters("user", "https://login.microsoftonline.com/tenant", method: method);
                    Assert.That((await provider.AcquireTokenAsync(approved)).AccessToken, Is.EqualTo("sql-token"));
                    inner.Verify(p => p.AcquireTokenAsync(approved), Times.Once);
                }
            }
            finally
            {
                foreach (var (method, provider) in previous)
                {
                    SqlAuthenticationProvider.SetProvider(method, provider);
                }
            }
        }

        private static SqlAuthenticationParameters CreateParameters(string userId, string authority, string resource = "https://database.windows.net/", string server = "test-server",
            SqlAuthenticationMethod method = SqlAuthenticationMethod.ActiveDirectoryInteractive)
        {
            // The SqlAuthenticationParameters constructor is internal to Microsoft.Data.SqlClient,
            // so we construct one via reflection (matching SqlClient's own invocation pattern).
            var ctor = typeof(SqlAuthenticationParameters).GetConstructors(
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic)[0];

            return (SqlAuthenticationParameters)ctor.Invoke(new object[]
            {
                method,
                server,
                "test-db",
                resource,
                authority ?? string.Empty,
                userId ?? string.Empty,
                string.Empty,
                Guid.NewGuid(),
                30,
            });
        }
    }
}
