//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable
using Microsoft.SqlTools.Hosting.Protocol.Contracts;

namespace Microsoft.SqlTools.ServiceLayer.DisasterRecovery.Contracts
{
    /// <summary>
    /// Parameters for the backup configuration information request
    /// </summary>
    public class BackupConfigInfoParams
    {
        public string OwnerUri { get; set; }
    }

    /// <summary>
    /// Response class which returns backup configuration information
    /// </summary>
    public class BackupConfigInfoResponse
    {
        public BackupConfigInfo BackupConfigInfo { get; set; }
    }

    /// <summary>
    /// Request class to get backup configuration information
    /// </summary>
    public class BackupConfigInfoRequest
    {
        public static readonly
            RequestType<BackupConfigInfoParams, BackupConfigInfoResponse> Type =
                RequestType<BackupConfigInfoParams, BackupConfigInfoResponse>.Create("backup/backupconfiginfo");
    }
}
