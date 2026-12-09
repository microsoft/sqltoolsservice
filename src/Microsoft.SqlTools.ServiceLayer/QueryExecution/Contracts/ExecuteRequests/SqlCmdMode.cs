//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System.Runtime.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace Microsoft.SqlTools.ServiceLayer.QueryExecution.Contracts.ExecuteRequests
{
    /// <summary>
    /// How an execution request decides whether to parse and execute its text in SQLCMD mode
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum SqlCmdMode
    {
        /// <summary>
        /// The execution never uses SQLCMD mode
        /// </summary>
        [EnumMember(Value = "off")]
        Off,

        /// <summary>
        /// The execution always uses SQLCMD mode
        /// </summary>
        [EnumMember(Value = "on")]
        On,

        /// <summary>
        /// The execution uses SQLCMD mode only if the executed text contains SQLCMD syntax
        /// </summary>
        [EnumMember(Value = "auto")]
        Auto,
    }
}
