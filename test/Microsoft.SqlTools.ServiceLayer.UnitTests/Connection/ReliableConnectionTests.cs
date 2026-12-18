//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlTools.ServiceLayer.Connection;
using Microsoft.SqlTools.LanguageService.Connection.Contracts;
using Microsoft.SqlTools.ServiceLayer.Connection.ReliableConnection;
using Microsoft.SqlTools.ServiceLayer.UnitTests.Utility;
using NUnit.Framework;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.Connection
{
    [TestFixture]
    /// <summary>
    /// Tests for ReliableConnection code
    /// </summary>
    public class ReliableConnectionTests
    {
        [Test]
        public void ReliableSqlConnectionUsesAzureToken()
        {
            ConnectionDetails details = TestObjects.GetTestConnectionDetails();
            details.UserName = "";
            details.Password = "";
            string connectionString = ConnectionService.BuildConnectionString(details);
            string azureAccountToken = "testAzureAccountToken";
            RetryPolicy retryPolicy = RetryPolicyFactory.CreateDefaultConnectionRetryPolicy();

            // If I create a ReliableSqlConnection using an azure account token
            var reliableConnection = new ReliableSqlConnection(connectionString, retryPolicy, retryPolicy, azureAccountToken);

            // Then the connection's azureAccountToken gets set
            Assert.AreEqual(azureAccountToken, reliableConnection.GetUnderlyingConnection().AccessToken);
        }

        [Test]
        public void AccessTokenCallbackRoundTripsToUnderlyingConnection()
        {
            string connectionString = ConnectionService.BuildConnectionString(TestObjects.GetTestConnectionDetails());
            RetryPolicy retryPolicy = RetryPolicyFactory.CreateNoRetryPolicy();
            var conn = new ReliableSqlConnection(connectionString, retryPolicy, retryPolicy, null);

            Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> callback =
                (_, __) => Task.FromResult(new SqlAuthenticationToken("tok", DateTimeOffset.UtcNow.AddHours(1)));

            conn.AccessTokenCallback = callback;

            Assert.That(conn.AccessTokenCallback, Is.SameAs(callback));
            Assert.That(conn.GetUnderlyingConnection().AccessTokenCallback, Is.SameAs(callback));
        }

        [Test]
        public void ConstructorSetsAccessTokenWhenTokenProvidedAndAuthNotSpecified()
        {
            ConnectionDetails details = TestObjects.GetTestConnectionDetails();
            // clear auth info so token is used
            details.UserName = "";
            details.Password = "";
            string connectionString = ConnectionService.BuildConnectionString(details);
            RetryPolicy retryPolicy = RetryPolicyFactory.CreateNoRetryPolicy();
            const string token = "my-access-token";

            var conn = new ReliableSqlConnection(connectionString, retryPolicy, retryPolicy, token);

            Assert.That(conn.GetUnderlyingConnection().AccessToken, Is.EqualTo(token));
        }

        [Test]
        public void ExecuteActionAsyncConvertsProviderFailureAfterCancellation()
        {
            using var cts = new CancellationTokenSource();
            var policy = RetryPolicyFactory.CreateNoRetryPolicy();
            Task operation = policy.ExecuteActionAsync(_ =>
            {
                cts.Cancel();
                return Task.FromException(new TestDbException());
            }, cts.Token);

            var error = Assert.ThrowsAsync<OperationCanceledException>(() => operation);
            Assert.That(error.CancellationToken, Is.EqualTo(cts.Token));
            Assert.That(operation.IsCanceled, Is.True);
        }

        [Test]
        public void ExecuteActionAsyncCancelsDuringRetryDelay()
        {
            var policy = new RetryPolicy.ProgressiveRetryPolicy(
                new AlwaysRetryStrategy(),
                maxRetryCount: 5,
                initialInterval: TimeSpan.FromSeconds(30),
                increment: TimeSpan.Zero)
            {
                FastFirstRetry = false
            };

            using var cts = new CancellationTokenSource();
            int attempts = 0;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            Task actionTask = policy.ExecuteActionAsync(_ =>
            {
                attempts++;
                if (attempts == 1)
                {
                    cts.CancelAfter(TimeSpan.FromMilliseconds(50));
                }
                return Task.FromException(new InvalidOperationException("transient"));
            }, cts.Token);

            Assert.ThrowsAsync<TaskCanceledException>(async () => await actionTask);
            sw.Stop();

            Assert.That(attempts, Is.EqualTo(1));
            Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)), "Async retry delay should cancel promptly instead of blocking in Thread.Sleep.");
        }

        [Test]
        public async Task ExecuteActionAsyncRetriesTransientFailuresAndSucceeds()
        {
            var policy = new RetryPolicy.ProgressiveRetryPolicy(
                new AlwaysRetryStrategy(),
                maxRetryCount: 3,
                initialInterval: TimeSpan.FromMilliseconds(10),
                increment: TimeSpan.Zero)
            {
                FastFirstRetry = true
            };

            int attempts = 0;
            int result = await policy.ExecuteActionAsync(_ =>
            {
                attempts++;
                if (attempts < 3)
                {
                    return Task.FromException<int>(new InvalidOperationException("transient"));
                }
                return Task.FromResult(42);
            }, CancellationToken.None);

            Assert.That(result, Is.EqualTo(42));
            Assert.That(attempts, Is.EqualTo(3));
        }

        private sealed class AlwaysRetryStrategy : RetryPolicy.IErrorDetectionStrategy
        {
            public bool CanRetry(Exception ex) => true;
            public bool ShouldIgnoreError(Exception ex) => false;
        }
    }
}
