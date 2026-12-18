//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Management.Common;
using Microsoft.SqlTools.Hosting.Protocol;
using Microsoft.SqlTools.Hosting.Protocol.Contracts;
using Microsoft.SqlTools.ServiceLayer.Connection;
using Microsoft.SqlTools.LanguageService.Connection;
using Microsoft.SqlTools.ServiceLayer.Connection.Contracts;
using Microsoft.SqlTools.LanguageService.Connection.Contracts;
using Microsoft.SqlTools.ServiceLayer.Connection.ReliableConnection;
using Microsoft.SqlTools.ServiceLayer.UnitTests.Utility;
using Microsoft.SqlTools.SqlCore.Connection;
using static Microsoft.SqlTools.Utility.SqlConstants;
using Moq;
using NUnit.Framework;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.Connection
{
    /// <summary>
    /// Unit tests for the RequestMfaTokenFromClient feature across ConnectionService —
    /// covers TryOpenConnection (cat 3), TryRequestRefreshAuthToken (cat 4),
    /// and the static helpers ConfigureSqlConnectionAuth / CreateServerConnection (cat 5).
    /// </summary>
    [TestFixture]
    public class RequestMfaTokenFromClientTests
    {
#region Test helpers    
        private static readonly DateTimeOffset FarFuture = DateTimeOffset.UtcNow.AddHours(1);

        private static Func<string, Task<(string token, DateTimeOffset expiresOn)>> MakeFetcher(string token = "fake-token")
            => _ => Task.FromResult((token, FarFuture));

        /// <summary>
        /// Factory that creates real ReliableSqlConnections and exposes the last one created,
        /// so tests can inspect properties set before Open() is called.
        /// </summary>
        private sealed class CapturingReliableConnectionFactory : ISqlConnectionFactory
        {
            public ReliableSqlConnection LastCreated { get; private set; }
            /// <summary>The azureAccountToken argument passed to the last CreateSqlConnection call.</summary>
            public string LastTokenArgument { get; private set; }

            public System.Data.Common.DbConnection CreateSqlConnection(
                string connectionString,
                string azureAccountToken,
                SqlRetryLogicBaseProvider retryProvider = null)
            {
                LastTokenArgument = azureAccountToken;
                var policy = RetryPolicyFactory.CreateNoRetryPolicy();
                var conn = new ReliableSqlConnection(connectionString, policy, policy, azureAccountToken);
                LastCreated = conn;
                return conn;
            }
        }

        /// <summary>
        /// ConnectionService subclass that overrides OpenConnectionAsync to throw immediately,
        /// bypassing the real network open without any static hook in production code.
        /// </summary>
        private sealed class FastFailConnectionService : ConnectionService
        {
            public FastFailConnectionService(ISqlConnectionFactory factory) : base(factory) { }

            protected override Task OpenConnectionAsync(DbConnection connection, CancellationToken token)
                => Task.FromException(new InvalidOperationException("Unit test: fast-fail open"));
        }

        /// <summary>
        /// Returns ConnectionDetails configured for AzureMFA with dummy account/tenant IDs.
        /// </summary>
        private static ConnectionDetails AzureMfaDetails() => new ConnectionDetails
        {
            ServerName = "fake-server",
            DatabaseName = "fake-db",
            AuthenticationType = AzureMFA,
            AccountId = "account-id",
            TenantId = "tenant-id",
            // UserName is required by BuildConnectionString when EnableSqlAuthenticationProvider
            // is true on the singleton (set by other tests in the full suite); providing a dummy
            // value keeps the tests hermetic regardless of prior-test contamination.
            UserName = "test@example.com",
        };

#endregion

        [SetUp]
        public void SetUp()
        {
            // Reset singleton flags so tests are hermetic regardless of what prior tests in the
            // full suite may have set. BuildConnectionString reads from Instance, not from a local
            // ConnectionService instance, so we need the singleton to be clean.
            ConnectionService.Instance.EnableSqlAuthenticationProvider = false;
            ConnectionService.Instance.RequestMfaTokenFromClient = false;
        }

        [TearDown]
        public void TearDown()
        {
            ConnectionService.Instance.EnableSqlAuthenticationProvider = false;
            ConnectionService.Instance.RequestMfaTokenFromClient = false;
        }

        [Test]
        public async Task TryOpenConnectionSetsAccessTokenCallbackWhenFlagTrue()
        {
            var factory = new CapturingReliableConnectionFactory();
            var svc = new FastFailConnectionService(factory) { RequestMfaTokenFromClient = true };

            await svc.Connect(new ConnectParams
            {
                OwnerUri = "test://uri-3-1",
                Connection = AzureMfaDetails()
            });

            Assert.That(factory.LastCreated, Is.Not.Null, "factory should have created a connection");
            Assert.That(factory.LastCreated.AccessTokenCallback, Is.Not.Null,
                "AccessTokenCallback should be set in RequestMfaTokenFromClient mode");
            Assert.That(factory.LastCreated.GetUnderlyingConnection().AccessToken, Is.Null,
                "static AccessToken should be null when using the callback path");
        }

        [Test]
        public async Task TryOpenConnectionSetsStaticTokenWhenFlagFalse()
        {
            const string staticToken = "static-azure-token";
            var factory = new CapturingReliableConnectionFactory();
            var svc = new FastFailConnectionService(factory) { RequestMfaTokenFromClient = false };

            var details = AzureMfaDetails();
            details.AzureAccountToken = staticToken;

            await svc.Connect(new ConnectParams
            {
                OwnerUri = "test://uri-3-2",
                Connection = details
            });

            Assert.That(factory.LastCreated, Is.Not.Null);
            Assert.That(factory.LastTokenArgument, Is.EqualTo(staticToken),
                "factory should have been called with the static token when RequestMfaTokenFromClient is false");
            Assert.That(factory.LastCreated.AccessTokenCallback, Is.Null,
                "AccessTokenCallback should be null in the static-token path");
        }

        [Test]
        public async Task TryOpenConnectionSetsAzureTokenFetcherOnConnectionInfoWhenFlagTrue()
        {
            var factory = new CapturingReliableConnectionFactory();
            var svc = new FastFailConnectionService(factory) { RequestMfaTokenFromClient = true };
            const string uri = "test://uri-3-3";

            // Pre-register a ConnectionInfo so it stays in the map even after a failed open
            var connInfo = new ConnectionInfo(factory, uri, AzureMfaDetails());
            svc.OwnerToConnectionMap[uri] = connInfo;

            await svc.Connect(new ConnectParams { OwnerUri = uri, Connection = AzureMfaDetails() });

            svc.TryFindConnection(uri, out var registeredInfo);
            Assert.That(registeredInfo?.AzureTokenFetcher, Is.Not.Null,
                "AzureTokenFetcher should be set on ConnectionInfo when RequestMfaTokenFromClient is true");
        }

        [Test]
        public async Task TryOpenConnectionDoesNotSetFetcherForNonAzureMfaAuth()
        {
            var factory = new CapturingReliableConnectionFactory();
            var svc = new FastFailConnectionService(factory) { RequestMfaTokenFromClient = true };

            var details = TestObjects.GetTestConnectionDetails(); // SqlLogin, no AzureMFA

            await svc.Connect(new ConnectParams
            {
                OwnerUri = "test://test-uri",
                Connection = details
            });

            Assert.That(factory.LastCreated, Is.Not.Null);
            Assert.That(factory.LastCreated.AccessTokenCallback, Is.Null,
                "AccessTokenCallback should not be set for non-AzureMFA connections");
            Assert.That(factory.LastCreated.GetUnderlyingConnection().AccessToken, Is.Null,
                "AccessToken should not be set for non-AzureMFA connections");
        }

        [Test]
        public async Task AzureTokenFetcherRequestsTokenFromClientOnEveryCall()
        {
            const string resource = "https://database.windows.net/";
            var serviceHost = new Mock<IProtocolEndpoint>();
            serviceHost
                .SetupSequence(h => h.SendRequest(SecurityTokenRequest.Type, It.IsAny<RequestSecurityTokenParams>(), true))
                .ReturnsAsync(new RequestSecurityTokenResponse { Token = "token-1", ExpiresOn = FarFuture.ToUnixTimeSeconds() })
                .ReturnsAsync(new RequestSecurityTokenResponse { Token = "token-2", ExpiresOn = FarFuture.ToUnixTimeSeconds() });

            var fetcher = await ConnectAndGetFetcher(serviceHost.Object, "test://test-uri-1", AzureMfaDetails());
            var (first, _) = await fetcher(resource);
            Assert.Throws<InvalidOperationException>(() => fetcher("https://other.example/"));
            var (second, _) = await fetcher(resource);

            Assert.Multiple(() =>
            {
                Assert.That(first, Is.EqualTo("token-1"));
                Assert.That(second, Is.EqualTo("token-2"),
                    "an unexpired token should not be cached, so a token the client refreshes is used right away");
                serviceHost.Verify(h => h.SendRequest(
                    SecurityTokenRequest.Type,
                    It.Is<RequestSecurityTokenParams>(p =>
                        p.Provider == "Azure" && p.AccountId == "account-id" && p.TenantId == "tenant-id" && p.Resource == resource),
                    true), Times.Exactly(2));
                serviceHost.Verify(h => h.SendRequest(SecurityTokenRequest.Type,
                    It.Is<RequestSecurityTokenParams>(p => p.Resource != resource), true), Times.Never);
            });
        }

        [Test]
        public async Task AzureTokenFetcherRequestsTokenForEachConnectionsAccount()
        {
            var serviceHost = new Mock<IProtocolEndpoint>();
            serviceHost
                .Setup(h => h.SendRequest(SecurityTokenRequest.Type, It.IsAny<RequestSecurityTokenParams>(), true))
                .ReturnsAsync((RequestType<RequestSecurityTokenParams, RequestSecurityTokenResponse> _, RequestSecurityTokenParams p, bool _) =>
                    new RequestSecurityTokenResponse { Token = $"token-for-{p.AccountId}", ExpiresOn = FarFuture.ToUnixTimeSeconds() });

            var details2 = AzureMfaDetails();
            details2.AccountId = "different-account-id";
            var fetcher1 = await ConnectAndGetFetcher(serviceHost.Object, "test://test-uri-1", AzureMfaDetails());
            var fetcher2 = await ConnectAndGetFetcher(serviceHost.Object, "test://test-uri-2", details2);

            var (token1, _) = await fetcher1("https://database.windows.net/");
            var (token2, _) = await fetcher2("https://database.windows.net/");

            Assert.Multiple(() =>
            {
                Assert.That(token1, Is.EqualTo("token-for-account-id"));
                Assert.That(token2, Is.EqualTo("token-for-different-account-id"));
            });
        }

        [Test]
        public async Task AzureTokenFetcherRejectsEmptyResourceWithoutRequestingToken()
        {
            var serviceHost = new Mock<IProtocolEndpoint>();

            var fetcher = await ConnectAndGetFetcher(serviceHost.Object, "test://test-uri-1", AzureMfaDetails());

            Assert.Throws<ArgumentException>(() => fetcher(string.Empty));
            serviceHost.Verify(h => h.SendRequest(SecurityTokenRequest.Type, It.IsAny<RequestSecurityTokenParams>(), It.IsAny<bool>()), Times.Never);
        }

        private static readonly RequestType<string, string> GetTokenRequest = RequestType<string, string>.Create("test/getToken");

        [TestCase("any-server", "https://management.azure.com/")]
        [TestCase("any-server", "https://graph.microsoft.com/")]
        [TestCase("any-server", "https://vault.azure.net/")]
        [TestCase("any-server", "https://database.windows.net.example/")]
        [TestCase("any-server", "https://database.windows.net/other")]
        [TestCase("selected.crm4.dynamics.com,5558", "https://other.crm4.dynamics.com/")]
        [TestCase("selected.crm4.dynamics.com,5558", "https://database.windows.net/")]
        public async Task UnapprovedAudienceNeverReachesClient(string server, string resource)
        {
            var host = new Mock<IProtocolEndpoint>();
            var details = AzureMfaDetails();
            details.ServerName = server;
            var fetch = await ConnectAndGetFetcher(host.Object, "test://audience", details);
            Assert.Throws<InvalidOperationException>(() => fetch(resource));
            host.Verify(h => h.SendRequest(SecurityTokenRequest.Type, It.IsAny<RequestSecurityTokenParams>(), true), Times.Never);
        }

        [Test]
        public async Task DataverseUsesEffectiveDataSourceFromConnectionString()
        {
            var host = new Mock<IProtocolEndpoint>();
            const string org = "example.crm4.dynamics.com";
            var details = AzureMfaDetails();
            details.ConnectionString = $"Data Source=tcp:{org},5558";
            host.Setup(h => h.SendRequest(SecurityTokenRequest.Type, It.IsAny<RequestSecurityTokenParams>(), true))
                .ReturnsAsync(new RequestSecurityTokenResponse { Token = "organization-token", ExpiresOn = FarFuture.ToUnixTimeSeconds() });

            var fetch = await ConnectAndGetFetcher(host.Object, "test://dataverse", details);
            var (token, _) = await fetch($"https://{org}");
            Assert.That(token, Is.EqualTo("organization-token"));
            host.Verify(h => h.SendRequest(SecurityTokenRequest.Type, It.Is<RequestSecurityTokenParams>(
                p => p.Resource == $"https://{org}/" && p.DataverseHost == org), true), Times.Once);
        }

        [Test]
        public async Task MissingMfaAccountCannotRequestAKeyVaultToken()
        {
            var host = new Mock<IProtocolEndpoint>();
            var details = AzureMfaDetails();
            details.AccountId = null;
            var fetch = await ConnectAndGetFetcher(host.Object, "test://missing-account", details);
            Assert.Throws<InvalidOperationException>(() => fetch("https://database.windows.net/"));
            host.Verify(h => h.SendRequest(SecurityTokenRequest.Type, It.IsAny<RequestSecurityTokenParams>(), true), Times.Never);
        }

        [TestCase("database.windows.net", "LOGIN.MICROSOFTONLINE.COM")]
        [TestCase("database.windows.net", "login.windows.net")]
        [TestCase("database.usgovcloudapi.net", "login.microsoftonline.us")]
        [TestCase("database.chinacloudapi.cn", "login.chinacloudapi.cn")]
        [TestCase("database.chinacloudapi.cn", "login.partner.microsoftonline.cn")]
        [TestCase("database.cloudapi.de", "login.microsoftonline.de")]
        public void AuthorityMatchesOnlyTheConfiguredCloud(string resourceHost, string authorityHost)
        {
            var policy = new SqlTokenAudience($"https://{resourceHost}/", null, "login.internal.example");
            Assert.That(policy.IsTrustedAuthority($"https://{authorityHost}:443/contoso.onmicrosoft.com/"), Is.True);
            Assert.That(policy.IsTrustedAuthority("https://login.internal.example/common"), Is.False);
            if (resourceHost != "database.windows.net")
            {
                Assert.That(policy.IsTrustedAuthority("https://login.microsoftonline.com/common"), Is.False);
            }
        }

        [Test]
        public void PrivateAuthorityRequiresExplicitConfiguration()
        {
            const string resource = "api://private-sql/SQL";
            const string authority = "https://login.internal.example/tenant";
            Assert.That(new SqlTokenAudience(resource, null).IsTrustedAuthority(authority), Is.False);
            var policy = new SqlTokenAudience(resource, null, "login.internal.example");
            Assert.That(policy.IsTrustedAuthority(authority), Is.True);
            Assert.That(policy.IsTrustedAuthority("https://other.internal.example/tenant"), Is.False);
        }

        [Test]
        public void PrivateCloudUsesConfiguredAudienceAndDataverseDomain()
        {
            var policy = new SqlTokenAudience("https://identity.example/SQL/", ".crm.internal.example");
            Assert.That(policy.Resolve("https://identity.example/SQL", "any-server", out _), Is.EqualTo("https://identity.example/SQL/"));
            Assert.Throws<InvalidOperationException>(() => policy.Resolve("https://identity.example/sql/", "any-server", out _));
            Assert.Throws<InvalidOperationException>(() => policy.Resolve("https://database.windows.net/", "any-server", out _));
            Assert.That(policy.Resolve("https://one.crm.internal.example/", "tcp:ONE.crm.internal.example,5558", out var org),
                Is.EqualTo("https://one.crm.internal.example/"));
            Assert.That(org, Is.EqualTo("one.crm.internal.example"));
        }

        [TestCase("crm.dynamics.com")]
        [TestCase("crm4.dynamics.com")]
        [TestCase("crm.microsoftdynamics.us")]
        [TestCase("crm.microsoftdynamics.de")]
        [TestCase("crm.appsplatform.us")]
        [TestCase("crm.dynamics.cn")]
        public void DataverseAudienceMatchesOnlyTheSelectedOrganization(string domain)
        {
            var policy = new SqlTokenAudience("https://sql.example/", null);
            string host = $"selected.{domain}";
            Assert.That(policy.Resolve($"https://{host}", $"tcp:{host},5558", out _), Is.EqualTo($"https://{host}/"));
            Assert.Throws<InvalidOperationException>(() => policy.Resolve($"https://other.{domain}/", host, out _));
        }

        [TestCase("other-sql", "other-partner", null, true)]
        [TestCase("selected.crm.dynamics.com", null, null, true)]
        [TestCase("selected.crm.dynamics.com", "other-partner", null, false)]
        [TestCase("other-sql", "selected.crm.dynamics.com", null, false)]
        [TestCase("selected.crm.dynamics.com", null, "other-partner", false)]
        [TestCase("tcp:selected.crm4.dynamics.com,5558", "other-partner", "structured-partner", false)]
        public void EffectiveDataverseConnectionRequiresASingleTarget(string primary, string rawPartner, string profilePartner, bool allowed)
        {
            var raw = new SqlConnectionStringBuilder { DataSource = primary, InitialCatalog = "db", Authentication = SqlAuthenticationMethod.ActiveDirectoryDefault };
            if (rawPartner != null)
            {
                raw.FailoverPartner = rawPartner;
            }
            var details = new ConnectionDetails { ConnectionString = raw.ConnectionString, FailoverPartner = profilePartner };
            if (allowed)
            {
                var builder = ConnectionService.CreateConnectionStringBuilder(details);
                Assert.That(builder.DataSource, Is.EqualTo(primary));
                Assert.That(builder.FailoverPartner, Is.EqualTo(rawPartner ?? string.Empty));
            }
            else
            {
                Assert.That(() => ConnectionService.BuildConnectionString(details), Throws.ArgumentException.With.Message.Contains("Failover Partner"));
            }
        }

        [TestCase("http://identity.example/SQL/")]
        [TestCase("https://user@identity.example/SQL/")]
        [TestCase("https://identity.example:443/SQL/")]
        [TestCase("https://identity.example/SQL/?q=1")]
        [TestCase("https://identity.example/SQL/#fragment")]
        [TestCase("https://identity.example/other/../SQL/")]
        [TestCase("https://identity.example/SQL%2F")]
        [TestCase("https://identity.example/SQL//")]
        public void PrivateSqlResourceRequiresAnExactMatch(string resource)
        {
            var policy = new SqlTokenAudience("https://identity.example/SQL/", null);
            Assert.Throws<InvalidOperationException>(() => policy.Resolve(resource, "server", out _));
            Assert.That(policy.Resolve("HTTPS://IDENTITY.EXAMPLE/SQL", "server", out _), Is.EqualTo("https://identity.example/SQL/"));
        }

        [Test]
        public void IncompleteCloudReportsWhichSettingIsRequired()
        {
            var policy = new SqlTokenAudience("unconfigured", null);
            Assert.That(() => policy.Resolve("https://database.windows.net/", "server", out _),
                Throws.InvalidOperationException.With.Message.Contains("MSSQL_ENTRA_SQL_RESOURCE"));
        }

        [Test]
        public void PrivateApplicationUriUsesTheOperatorConfiguredResource()
        {
            var policy = new SqlTokenAudience("api://private-sql/SQL", null);
            Assert.That(policy.Resolve("api://PRIVATE-SQL/SQL/", "server", out _), Is.EqualTo("api://private-sql/SQL"));
            Assert.Throws<InvalidOperationException>(() => policy.Resolve("api://private-sql/sql", "server", out _));
        }

        [Test]
        public async Task ParallelHandlerGetsTokenThatClientSendsWhileHandlerWaits()
        {
            using var connection = new InMemoryProtocolConnection(parallelMessageProcessing: true);
            Task<string> handlerToken = await SendGetTokenRequest(connection, isParallelProcessingSupported: true);

            Message tokenRequest = await ReadMessageAsync(connection, m => m.Method == SecurityTokenRequest.Type.MethodName);
            await connection.SendResponseAsync(tokenRequest, new RequestSecurityTokenResponse
            {
                Token = "token-from-client",
                ExpiresOn = FarFuture.ToUnixTimeSeconds(),
            });

            Assert.That(await handlerToken.WaitAsync(InMemoryProtocolConnection.Timeout), Is.EqualTo("token-from-client"));
        }

        [Test]
        public async Task InlineHandlerFailsInsteadOfWaitingForTokenFromClient()
        {
            // A handler that isn't run in parallel blocks the message loop, which then can't read the client's response.
            using var connection = new InMemoryProtocolConnection(parallelMessageProcessing: true);
            Task<string> handlerToken = await SendGetTokenRequest(connection, isParallelProcessingSupported: false);

            Assert.ThrowsAsync<InvalidOperationException>(() => handlerToken.WaitAsync(InMemoryProtocolConnection.Timeout));
            Message response = await ReadMessageAsync(connection, m => m.MessageType == MessageType.Response);
            Assert.That(response.Id, Is.EqualTo(new MessageId(1)), "The handler should respond without requesting a token from the client.");
        }

        /// <summary>
        /// Connects in RequestMfaTokenFromClient mode through <paramref name="connection"/>, registers a handler that
        /// gets a token with the connection's token fetcher, and sends it a request from the client.
        /// </summary>
        /// <returns>The token the handler got.</returns>
        private static async Task<Task<string>> SendGetTokenRequest(InMemoryProtocolConnection connection, bool isParallelProcessingSupported)
        {
            var fetcher = await ConnectAndGetFetcher(connection.Endpoint, "test://test-uri-1", AzureMfaDetails());
            var handlerToken = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Endpoint.SetRequestHandler(GetTokenRequest, async (resource, requestContext) =>
            {
                try
                {
                    handlerToken.SetResult((await fetcher(resource)).token);
                }
                catch (Exception ex)
                {
                    handlerToken.SetException(ex);
                }

                await requestContext.SendResult(null);
            }, isParallelProcessingSupported);

            await connection.SendRequestAsync(GetTokenRequest, new MessageId(1), "https://database.windows.net/");
            return handlerToken.Task;
        }

        /// <summary>
        /// Reads messages the endpoint sent to the client until one matches <paramref name="predicate"/>.
        /// </summary>
        private static async Task<Message> ReadMessageAsync(InMemoryProtocolConnection connection, Func<Message, bool> predicate)
        {
            while (true)
            {
                Message message = await connection.ReadMessageAsync();
                if (predicate(message))
                {
                    return message;
                }
            }
        }

        /// <summary>
        /// Connects in RequestMfaTokenFromClient mode with <paramref name="serviceHost"/> as the client
        /// and returns the token fetcher set on the connection.
        /// </summary>
        private static async Task<Func<string, Task<(string token, DateTimeOffset expiresOn)>>> ConnectAndGetFetcher(
            IProtocolEndpoint serviceHost, string uri, ConnectionDetails details)
        {
            var factory = new CapturingReliableConnectionFactory();
            var svc = new FastFailConnectionService(factory) { RequestMfaTokenFromClient = true, ServiceHost = serviceHost };

            // Pre-register a ConnectionInfo so it stays in the map even after a failed open
            svc.OwnerToConnectionMap[uri] = new ConnectionInfo(factory, uri, details);
            await svc.Connect(new ConnectParams { OwnerUri = uri, Connection = details });

            svc.TryFindConnection(uri, out var info);
            Assert.That(info?.AzureTokenFetcher, Is.Not.Null);
            return info.AzureTokenFetcher;
        }

        [Test]
        public async Task TryRequestRefreshAuthToken()
        {
            var svc = new ConnectionService(TestObjects.GetTestSqlConnectionFactory())
            {
                RequestMfaTokenFromClient = true
            };

            bool result = await svc.TryRequestRefreshAuthToken("test://test-uri");
            Assert.That(result, Is.False, "TryRequestRefreshAuthToken should return false in RequestMfaTokenFromClient mode");

            svc = new ConnectionService(TestObjects.GetTestSqlConnectionFactory())
            {
                EnableSqlAuthenticationProvider = true
            };

            result = await svc.TryRequestRefreshAuthToken("test://test-uri");
            Assert.That(result, Is.False, "TryRequestRefreshAuthToken should return false when EnableSqlAuthenticationProvider is true");
        }

        [Test]
        public void ConfigureSqlConnectionAuthSetsAccessTokenCallbackFromFetcherForDirectSqlConnection()
        {
            var connInfo = TestObjects.GetTestConnectionInfo();
            connInfo.ConnectionDetails.AuthenticationType = AzureMFA;
            int fetchCount = 0;
            connInfo.AzureTokenFetcher = _ =>
            {
                fetchCount++;
                return Task.FromResult(("prefetched-token", FarFuture));
            };

            var sqlConn = new SqlConnection("Server=fake;");
            ConnectionService.ConfigureSqlConnectionAuth(sqlConn, connInfo);

            Assert.Multiple(() =>
            {
                Assert.That(sqlConn.AccessToken, Is.Null,
                    "AccessToken should remain null when using the callback path");
                Assert.That(sqlConn.AccessTokenCallback, Is.Not.Null,
                    "Direct SqlConnection callers should keep AccessTokenCallback so SqlClient can refresh tokens");
                Assert.That(fetchCount, Is.EqualTo(0),
                    "Fetcher should not be called until SqlClient invokes the callback");
            });
        }

        [Test]
        public void ConfigureSqlConnectionAuthSetsStaticTokenFromFetcherForServerConnection()
        {
            var connInfo = TestObjects.GetTestConnectionInfo();
            connInfo.ConnectionDetails.AuthenticationType = AzureMFA;
            connInfo.AzureResourceUri = "https://database.windows.net/";
            int fetchCount = 0;
            connInfo.AzureTokenFetcher = _ =>
            {
                fetchCount++;
                return Task.FromResult(("prefetched-token", FarFuture));
            };

            var sqlConn = new SqlConnection("Server=fake;");
            ConnectionService.ConfigureSqlConnectionAuth(sqlConn, connInfo, isSmoServerConnection: true);

            Assert.Multiple(() =>
            {
                Assert.That(sqlConn.AccessToken, Is.EqualTo("prefetched-token"),
                    "SMO-bound SqlConnections need a pre-fetched static token");
                Assert.That(sqlConn.AccessTokenCallback, Is.Null,
                    "SMO refresh writes AccessToken, which cannot be combined with AccessTokenCallback");
                Assert.That(fetchCount, Is.EqualTo(1),
                    "Fetcher should be called exactly once to pre-fetch the initial token");
            });
        }

        [Test]
        public void ConfigureSqlConnectionAuthSetsAccessTokenWhenFetcherNullAndTokenSet()
        {
            const string token = "static-token";
            var connInfo = TestObjects.GetTestConnectionInfo();
            connInfo.ConnectionDetails.AuthenticationType = AzureMFA;
            connInfo.ConnectionDetails.AzureAccountToken = token;
            connInfo.AzureTokenFetcher = null;

            var sqlConn = new SqlConnection("Server=fake;");
            ConnectionService.ConfigureSqlConnectionAuth(sqlConn, connInfo);

            Assert.That(sqlConn.AccessToken, Is.EqualTo(token),
                "static AccessToken should be set when AzureAccountToken is present and no fetcher");
            Assert.That(sqlConn.AccessTokenCallback, Is.Null,
                "AccessTokenCallback should remain null in the static-token path");
        }

        [Test]
        public void ConfigureSqlConnectionAuthSetsNeitherTokenWhenNotAzureMfa()
        {
            var connInfo = TestObjects.GetTestConnectionInfo();
            connInfo.ConnectionDetails.AuthenticationType = SqlLogin;
            connInfo.AzureTokenFetcher = MakeFetcher();
            connInfo.ConnectionDetails.AzureAccountToken = "some-token";

            var sqlConn = new SqlConnection("Server=fake;");
            ConnectionService.ConfigureSqlConnectionAuth(sqlConn, connInfo);

            Assert.That(sqlConn.AccessToken, Is.Null, "AccessToken should not be set for non-AzureMFA auth");
            Assert.That(sqlConn.AccessTokenCallback, Is.Null, "AccessTokenCallback should not be set for non-AzureMFA auth");
        }

        [Test]
        public void CreateServerConnectionReturnsCallbackServerConnectionWhenFetcherSet()
        {
            var connInfo = TestObjects.GetTestConnectionInfo();
            connInfo.ConnectionDetails.AuthenticationType = AzureMFA;
            connInfo.AzureTokenFetcher = MakeFetcher();

            var sqlConn = new SqlConnection("Server=fake;");
            ServerConnection serverConn = ConnectionService.CreateServerConnection(sqlConn, connInfo);

            Assert.That(serverConn.AccessToken, Is.InstanceOf<CallbackAzureAccessToken>(),
                "ServerConnection should use CallbackAzureAccessToken when AzureTokenFetcher is set");
        }

        [Test]
        public void CreateServerConnectionReturnsAzureAccessTokenServerConnectionWhenStaticTokenSet()
        {
            var connInfo = TestObjects.GetTestConnectionInfo();
            connInfo.ConnectionDetails.AuthenticationType = AzureMFA;
            connInfo.ConnectionDetails.AzureAccountToken = "static-token";
            connInfo.AzureTokenFetcher = null;

            var sqlConn = new SqlConnection("Server=fake;");
            ServerConnection serverConn = ConnectionService.CreateServerConnection(sqlConn, connInfo);

            Assert.That(serverConn.AccessToken, Is.InstanceOf<AzureAccessToken>(),
                "ServerConnection should use AzureAccessToken when only a static token is available");
        }

        [Test]
        public void CreateServerConnectionRequestsTokenForLastResourceRequested()
        {
            string requestedResource = null;
            var connInfo = TestObjects.GetTestConnectionInfo();
            connInfo.ConnectionDetails.AuthenticationType = AzureMFA;
            connInfo.AzureTokenFetcher = resource =>
            {
                requestedResource = resource;
                return Task.FromResult(("dataverse-token", FarFuture));
            };
            connInfo.AzureResourceUri = "https://orgABCDEFG.crm.dynamics.com/";

            var sqlConn = new SqlConnection("Server=fake;");
            ServerConnection serverConn = ConnectionService.CreateServerConnection(sqlConn, connInfo);

            var renewable = serverConn.AccessToken as CallbackAzureAccessToken;
            Assert.That(renewable, Is.Not.Null);

            string token = renewable.GetAccessToken();

            Assert.Multiple(() =>
            {
                Assert.That(token, Is.EqualTo("dataverse-token"));
                Assert.That(requestedResource, Is.EqualTo("https://orgABCDEFG.crm.dynamics.com/"),
                    "SMO IRenewableToken path must request a token for the resource the SqlClient FedAuth handshake last captured, not the SQL default");
            });
        }

        [Test]
        public void CreateServerConnectionReturnsPlainServerConnectionWhenNoToken()
        {
            var connInfo = TestObjects.GetTestConnectionInfo();
            // Default details have no Azure token and SqlLogin auth
            connInfo.AzureTokenFetcher = null;

            var sqlConn = new SqlConnection("Server=fake;");
            ServerConnection serverConn = ConnectionService.CreateServerConnection(sqlConn, connInfo);

            Assert.That(serverConn.AccessToken, Is.Null,
                "ServerConnection should have no IRenewableToken when no Azure token is configured");
        }

        [Test]
        public void TryUpdateAccessTokenNoOpsWhenAzureTokenFetcherIsSet()
        {
            var connInfo = TestObjects.GetTestConnectionInfo();
            connInfo.ConnectionDetails.AuthenticationType = AzureMFA;
            connInfo.ConnectionDetails.AzureAccountToken = "initial-token";
            connInfo.ConnectionDetails.ExpiresOn = (int)DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
            connInfo.AzureTokenFetcher = MakeFetcher();

            bool updated = connInfo.TryUpdateAccessToken(new Microsoft.SqlTools.SqlCore.Connection.SecurityToken
            {
                Token = "client-supplied-token",
                ExpiresOn = (int)DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
            });

            Assert.Multiple(() =>
            {
                Assert.That(updated, Is.False,
                    "TryUpdateAccessToken should no-op in RequestMfaTokenFromClient mode");
                Assert.That(connInfo.ConnectionDetails.AzureAccountToken, Is.EqualTo("initial-token"),
                    "AzureAccountToken should not be overwritten with the client-supplied static token in callback mode");
            });
        }

        [Test]
        public void TryUpdateAccessTokenStillUpdatesWhenAzureTokenFetcherIsNull()
        {
            var connInfo = TestObjects.GetTestConnectionInfo();
            connInfo.ConnectionDetails.AuthenticationType = AzureMFA;
            connInfo.ConnectionDetails.AzureAccountToken = "stale-token";
            connInfo.ConnectionDetails.ExpiresOn = (int)DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
            connInfo.IsAzureAuth = true;
            connInfo.AzureTokenFetcher = null;

            int newExpiry = (int)DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
            bool updated = connInfo.TryUpdateAccessToken(new Microsoft.SqlTools.SqlCore.Connection.SecurityToken
            {
                Token = "fresh-token",
                ExpiresOn = newExpiry
            });

            Assert.Multiple(() =>
            {
                Assert.That(updated, Is.True);
                Assert.That(connInfo.ConnectionDetails.AzureAccountToken, Is.EqualTo("fresh-token"));
                Assert.That(connInfo.ConnectionDetails.ExpiresOn, Is.EqualTo(newExpiry));
            });
        }
    }
}
