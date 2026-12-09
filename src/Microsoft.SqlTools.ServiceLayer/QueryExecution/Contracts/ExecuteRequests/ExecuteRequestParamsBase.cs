//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

namespace Microsoft.SqlTools.ServiceLayer.QueryExecution.Contracts.ExecuteRequests
{
    /// <summary>
    /// Basic parameters that are required for executing a query
    /// </summary>
    public abstract class ExecuteRequestParamsBase
    {
        /// <summary>
        /// URI for the editor that is asking for the query execute
        /// </summary>
        public string OwnerUri { get; set; }

        /// <summary>
        /// Execution plan options
        /// </summary>
        public ExecutionPlanOptions ExecutionPlanOptions { get; set; }

        /// <summary>
        /// Flag to get full column schema via additional queries.
        /// </summary>
        public bool GetFullColumnSchema { get; set; }

        /// <summary>
        /// Legacy flag for whether to parse and execute the query in SQLCMD mode. Ignored when
        /// <see cref="SqlCmdMode"/> is set. When both are omitted, the SQLCMD mode from the query
        /// execution settings for the owner URI is used.
        /// </summary>
        public bool? IsSqlCmdMode { get; set; }

        /// <summary>
        /// How this execution decides whether to use SQLCMD mode. When set, takes precedence over
        /// <see cref="IsSqlCmdMode"/> and the query execution settings.
        /// </summary>
        public SqlCmdMode? SqlCmdMode { get; set; }
    }
}
