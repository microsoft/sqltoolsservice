//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable
#pragma warning disable CS8632

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.SqlServer.Management.Common;
using Microsoft.SqlTools.LanguageService.Connection.Contracts;
using Microsoft.SqlTools.SqlCore.Connection;
using Microsoft.SqlTools.Utility;

namespace Microsoft.SqlTools.ServiceLayer.Connection
{
    /// <summary>
    /// Information pertaining to a unique connection instance.
    /// </summary>
    public class ConnectionInfo : Microsoft.SqlTools.LanguageService.LanguageServices.ConnectionInfoBase
    {
        private static readonly DateTime UnixEpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// Constructor
        /// </summary>
        public ConnectionInfo(ISqlConnectionFactory factory, string ownerUri, ConnectionDetails details)
            : base(ownerUri, details)
        {
            Factory = factory;
            ConnectionId = Guid.NewGuid();
        }

        /// <summary>
        /// Unique Id, helpful to identify a connection info object
        /// </summary>
        public Guid ConnectionId { get; private set; }

        /// <summary>
        /// Factory used for creating the SQL connection associated with the connection info.
        /// </summary>
        public ISqlConnectionFactory Factory { get; private set; }

        /// <summary>
        /// A map containing all connections to the database that are associated with 
        /// this ConnectionInfo's OwnerUri.
        /// This is internal for testing access only
        /// </summary>
        internal readonly ConcurrentDictionary<string, DbConnection> ConnectionTypeToConnectionMap =
            new ConcurrentDictionary<string, DbConnection>();

        internal SemaphoreSlim DefaultConnectionGate { get; } = new(1, 1);
        internal SemaphoreSlim SecondaryConnectionGate { get; } = new(1, 1);
        internal volatile string PendingSecondaryDatabase;

        internal async Task EnterDatabaseContextAsync(CancellationToken cancellationToken)
        {
            // Wait for secondary opens first so an independent primary can still release SQL locks.
            await SecondaryConnectionGate.WaitAsync(cancellationToken);
            try
            {
                await DefaultConnectionGate.WaitAsync(cancellationToken);
            }
            catch
            {
                SecondaryConnectionGate.Release();
                throw;
            }
        }

        internal void ExitDatabaseContext()
        {
            DefaultConnectionGate.Release();
            SecondaryConnectionGate.Release();
        }

        // The gate protects acquisition and eviction, but the write can finish concurrently
        // with eviction. Whichever side releases the lease second owns disposal.
        private DbConnection leasedEditConnection;

        internal bool IsEditConnectionLeased(DbConnection connection)
            => connection != null && Volatile.Read(ref leasedEditConnection) == connection;

        internal void LeaseEditConnection(DbConnection connection)
        {
            if (Interlocked.CompareExchange(ref leasedEditConnection, connection, null) != null)
            {
                throw new InvalidOperationException(SR.EditDataCommitInProgress);
            }
        }

        internal void ReleaseEditConnection(DbConnection connection)
        {
            if (Interlocked.CompareExchange(ref leasedEditConnection, null, connection) != connection)
            {
                connection.Dispose();
            }
        }

        /// <summary>
        /// Returns true if the db connection is to any cloud instance
        /// </summary>
        public override bool IsCloud { get; set; }

        /// <summary>
        /// Returns true if the db connection is to a SQL db instance
        /// </summary>
        public bool IsSqlDb { get; set; }

        /// <summary>
        /// Returns true if the sql connection is to a DW instance
        /// </summary>
        public bool IsSqlDW { get; set; }

        /// <summary>
        /// Returns true if Authentication mode is AzureMFA, determines if Access token is in use.
        /// </summary>
        public bool IsAzureAuth { get; set; }

        /// <summary>
        /// Delegate to fetch a fresh Azure access token from the client via <c>account/securityTokenRequest</c>
        /// for a given target resource.
        /// Only used when RequestMfaTokenFromClient is enabled.
        /// </summary>
        public Func<string, Task<(string token, DateTimeOffset expiresOn)>> AzureTokenFetcher { get; set; }

        /// <summary>
        /// The Entra resource URI for this connection
        /// (e.g. <c>https://database.windows.net/</c> for Azure SQL or
        /// <c>https://[org].crm.dynamics.com/</c> for a Dataverse TDS endpoint).
        ///
        /// Captured because SMO's <c>IRenewableToken.GetAccessToken()</c> has no per-call resource parameter.
        /// The SqlClient handshake on connection open populates this with the resource the server requires,
        /// so SMO can request a fresh token for the correct resource later. Set with the first AccessTokenCallback invocation.
        /// </summary>
        public string AzureResourceUri { get; set; }

        internal async Task<string> GetAzureTokenAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fetcher = AzureTokenFetcher;
            return fetcher == null
                ? ConnectionDetails.AzureAccountToken
                : (await fetcher(AzureResourceUri).WaitAsync(cancellationToken)).token;
        }

        internal Contracts.ServerInfo InitialServerInfo { get; set; }

        /// <summary>
        /// Returns the connection Engine Edition
        /// </summary>
        public DatabaseEngineEdition EngineEdition { get; set; }

        /// <summary>
        /// Returns the major version number of the db we are connected to 
        /// </summary>
        public int MajorVersion { get; set; }

        /// <summary>
        /// All DbConnection instances held by this ConnectionInfo
        /// </summary>
        public ICollection<DbConnection> AllConnections
        {
            get
            {
                return ConnectionTypeToConnectionMap.Values;
            }
        }

        /// <summary>
        /// All connection type strings held by this ConnectionInfo
        /// </summary>
        /// <returns></returns>
        public ICollection<string> AllConnectionTypes
        {
            get
            {
                return ConnectionTypeToConnectionMap.Keys;
            }
        }

        public bool HasConnectionType(string connectionType)
        {
            connectionType = connectionType ?? ConnectionType.Default;
            return ConnectionTypeToConnectionMap.ContainsKey(connectionType);
        }

        /// <summary>
        /// The count of DbConnectioninstances held by this ConnectionInfo 
        /// </summary>
        public int CountConnections
        {
            get
            {
                return ConnectionTypeToConnectionMap.Count;
            }
        }

        /// <summary>
        /// Try to get the DbConnection associated with the given connection type string. 
        /// </summary>
        /// <returns>true if a connection with type connectionType was located and out connection was set, 
        /// false otherwise </returns>
        /// <exception cref="ArgumentException">Thrown when connectionType is null or empty</exception>
        public override bool TryGetConnection(string connectionType, out DbConnection connection)
        {
            Validate.IsNotNullOrEmptyString("Connection Type", connectionType);
            return ConnectionTypeToConnectionMap.TryGetValue(connectionType, out connection);
        }

        /// <summary>
        /// Adds a DbConnection to this object and associates it with the given 
        /// connection type string. If a connection already exists with an identical 
        /// connection type string, it is not overwritten. Ignores calls where connectionType = null
        /// </summary>
        /// <exception cref="ArgumentException">Thrown when connectionType is null or empty</exception>
        public void AddConnection(string connectionType, DbConnection connection)
        {
            Validate.IsNotNullOrEmptyString("Connection Type", connectionType);
            ConnectionTypeToConnectionMap.TryAdd(connectionType, connection);
        }

        /// <summary>
        /// Removes the single DbConnection instance associated with string connectionType
        /// </summary>
        /// <exception cref="ArgumentException">Thrown when connectionType is null or empty</exception>
        public void RemoveConnection(string connectionType)
        {
            Validate.IsNotNullOrEmptyString("Connection Type", connectionType);
            ConnectionTypeToConnectionMap.TryRemove(connectionType, out _);
        }

        /// <summary>
        /// Removes all DbConnection instances held by this object
        /// </summary>
        public void RemoveAllConnections()
        {
            foreach (var type in AllConnectionTypes)
            {
                ConnectionTypeToConnectionMap.TryRemove(type, out _);
            }
        }

        /// <summary>
        /// Updates the Auth Token and Expires On fields when <see cref="AzureTokenFetcher"/> is not set.
        /// </summary>
        public bool TryUpdateAccessToken(SecurityToken? securityToken)
        {
            if (AzureTokenFetcher != null)
            {
                return false;
            }

            if (securityToken != null && !string.IsNullOrEmpty(securityToken.Token) && IsAzureAuth && IsAccessTokenExpired)
            {
                ConnectionDetails.AzureAccountToken = securityToken.Token;
                ConnectionDetails.ExpiresOn = securityToken.ExpiresOn;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Returns true if Access token saved in connection details is expired or about to expire in 2 minutes.
        /// </summary>
        private bool IsAccessTokenExpired
        {
            get
            {
                if (IsAzureAuth && ConnectionDetails.ExpiresOn != null && double.TryParse(ConnectionDetails.ExpiresOn.ToString(), out var expiresOn))
                {
                    DateTime dateTime = UnixEpochUtc.AddSeconds(expiresOn);

                    // Check if access token is already expired or shall expire in 2 minutes.
                    if (dateTime <= DateTime.UtcNow.AddMinutes(2))
                    {
                        Logger.Verbose("Access token found expired.");
                        return true;
                    }
                }
                return false;
            }
        }
    }
}
