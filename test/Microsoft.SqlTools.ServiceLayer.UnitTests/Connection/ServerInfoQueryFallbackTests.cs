//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using Microsoft.SqlTools.ServiceLayer.Connection.ReliableConnection;
using NUnit.Framework;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.Connection
{
    /// <summary>
    /// Verifies that server info queries fall back when an endpoint rejects part of the query, so optional
    /// metadata can't fail the connection.
    /// </summary>
    [TestFixture]
    public class ServerInfoQueryFallbackTests
    {
        private const string DatabasePropertyFunction = "DATABASEPROPERTYEX";
        private const string NoLockHint = "WITH (NOLOCK)";

        /// <summary>
        /// Endpoints such as Dataverse reject DATABASEPROPERTYEX; server info still loads without the service properties.
        /// </summary>
        [Test]
        public void ServerInfoFallsBackWhenDatabasePropertiesAreUnsupported()
        {
            var attempted = new List<string>();

            ReliableConnectionHelper.ServerInfo serverInfo = ReliableConnectionHelper.ExecuteWithFallback(
                SqlConnectionHelperScripts.ServerInfoQueries,
                commandText =>
                {
                    attempted.Add(commandText);
                    if (commandText.Contains(DatabasePropertyFunction))
                    {
                        throw new FakeDbException("'DATABASEPROPERTYEX' is not a recognized built-in function name.");
                    }
                    return ReadServerInfo(columnCount: 7);
                });

            Assert.That(attempted.Count, Is.EqualTo(3));
            Assert.That(attempted.Last(), Does.Not.Contain(DatabasePropertyFunction));
            Assert.That(attempted.Last(), Does.Contain(NoLockHint));
            Assert.That(serverInfo.EngineEditionId, Is.EqualTo(5));
            Assert.That(serverInfo.ServerMajorVersion, Is.EqualTo(16));
            Assert.That(serverInfo.DatabaseServiceTier, Is.Null);
            Assert.That(serverInfo.DatabaseServiceObjective, Is.Null);
        }

        /// <summary>
        /// Endpoints that reject both NOLOCK and DATABASEPROPERTYEX reach the last query.
        /// </summary>
        [Test]
        public void ServerInfoFallsBackToLastQuery()
        {
            var attempted = new List<string>();

            string result = ReliableConnectionHelper.ExecuteWithFallback(
                SqlConnectionHelperScripts.ServerInfoQueries,
                commandText =>
                {
                    attempted.Add(commandText);
                    if (commandText.Contains(DatabasePropertyFunction) || commandText.Contains(NoLockHint))
                    {
                        throw new FakeDbException("Unsupported");
                    }
                    return commandText;
                });

            Assert.That(attempted.Count, Is.EqualTo(SqlConnectionHelperScripts.ServerInfoQueries.Count));
            Assert.That(result, Is.EqualTo(SqlConnectionHelperScripts.ServerInfoQueries.Last()));
        }

        /// <summary>
        /// Servers that support every query keep the database service properties from the first query.
        /// </summary>
        [Test]
        public void ServerInfoUsesFirstQueryWhenSupported()
        {
            var attempted = new List<string>();

            ReliableConnectionHelper.ServerInfo serverInfo = ReliableConnectionHelper.ExecuteWithFallback(
                SqlConnectionHelperScripts.ServerInfoQueries,
                commandText =>
                {
                    attempted.Add(commandText);
                    return ReadServerInfo(columnCount: 9);
                });

            Assert.That(attempted, Is.EqualTo(new[] { SqlConnectionHelperScripts.EngineEdition }));
            Assert.That(serverInfo.DatabaseServiceTier, Is.EqualTo("Premium"));
            Assert.That(serverInfo.DatabaseServiceObjective, Is.EqualTo("P2"));
        }

        /// <summary>
        /// When every query fails, the last database error is surfaced as before.
        /// </summary>
        [Test]
        public void LastQueryFailureIsThrown()
        {
            int attempts = 0;

            var ex = Assert.Throws<FakeDbException>(() => ReliableConnectionHelper.ExecuteWithFallback<string>(
                SqlConnectionHelperScripts.ServerInfoQueries,
                commandText => throw new FakeDbException("attempt " + ++attempts)));

            Assert.That(attempts, Is.EqualTo(SqlConnectionHelperScripts.ServerInfoQueries.Count));
            Assert.That(ex.Message, Is.EqualTo("attempt " + attempts));
        }

        /// <summary>
        /// Errors that aren't database errors aren't retried.
        /// </summary>
        [Test]
        public void NonDatabaseErrorsAreNotRetried()
        {
            int attempts = 0;

            Assert.Throws<InvalidOperationException>(() => ReliableConnectionHelper.ExecuteWithFallback<string>(
                SqlConnectionHelperScripts.ServerInfoQueries,
                commandText =>
                {
                    attempts++;
                    throw new InvalidOperationException();
                }));

            Assert.That(attempts, Is.EqualTo(1));
        }

        /// <summary>
        /// Reading the engine edition doesn't need, and doesn't query, database service properties.
        /// </summary>
        [Test]
        public void EngineEditionQueriesSkipDatabaseProperties()
        {
            Assert.That(SqlConnectionHelperScripts.EngineEditionQueries, Is.Not.Empty);
            Assert.That(SqlConnectionHelperScripts.EngineEditionQueries, Has.None.Contains(DatabasePropertyFunction));
        }

        private static ReliableConnectionHelper.ServerInfo ReadServerInfo(int columnCount)
        {
            using (var result = new DataTable())
            {
                for (int i = 0; i < columnCount; i++)
                {
                    result.Columns.Add("Column" + i, typeof(object));
                }
                object[] row = { 5, "16.0.1000.0", "RTM", "SQL Azure", "machine", "server", 1, "Premium", "P2" };
                Array.Resize(ref row, columnCount);
                result.Rows.Add(row);
                using (var reader = result.CreateDataReader())
                {
                    return ReliableConnectionHelper.ReadServerInfo(reader);
                }
            }
        }

        private class FakeDbException : DbException
        {
            public FakeDbException(string message) : base(message)
            {
            }
        }
    }
}
