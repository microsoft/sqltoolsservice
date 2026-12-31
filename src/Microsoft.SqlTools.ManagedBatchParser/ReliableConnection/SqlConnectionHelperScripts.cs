//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System.Collections.Generic;

namespace Microsoft.SqlTools.ServiceLayer.Connection.ReliableConnection
{
    static class SqlConnectionHelperScripts
    {
        private const string ServerProperties = "SELECT SERVERPROPERTY('EngineEdition'), SERVERPROPERTY('productversion'), SERVERPROPERTY ('productlevel'), SERVERPROPERTY ('edition'), SERVERPROPERTY ('MachineName'), SERVERPROPERTY ('ServerName'), (SELECT CASE WHEN EXISTS (SELECT TOP 1 1 from [sys].[all_columns] WITH (NOLOCK) WHERE name = N'xml_index_type' AND OBJECT_ID(N'sys.xml_indexes') = object_id) THEN 1 ELSE 0 END AS SXI_PRESENT)";
        private const string ServerPropertiesWithLock = "SELECT SERVERPROPERTY('EngineEdition'), SERVERPROPERTY('productversion'), SERVERPROPERTY ('productlevel'), SERVERPROPERTY ('edition'), SERVERPROPERTY ('MachineName'), SERVERPROPERTY ('ServerName'), (SELECT CASE WHEN EXISTS (SELECT TOP 1 1 from [sys].[all_columns] WHERE name = N'xml_index_type' AND OBJECT_ID(N'sys.xml_indexes') = object_id) THEN 1 ELSE 0 END AS SXI_PRESENT)";
        private const string DatabaseServiceProperties = ", DATABASEPROPERTYEX(DB_NAME(), 'Edition'), DATABASEPROPERTYEX(DB_NAME(), 'ServiceObjective')";

        public const string EngineEdition = ServerProperties + DatabaseServiceProperties;
        public const string EngineEditionWithLock = ServerPropertiesWithLock + DatabaseServiceProperties;

        /// <summary>
        /// Queries for server info, tried in order until one succeeds. WITH (NOLOCK) doesn't work for Azure DW or
        /// SqlOnDemand, and some TDS endpoints (e.g. Dataverse) reject DATABASEPROPERTYEX, so the last two queries
        /// skip the optional database service properties.
        /// </summary>
        public static readonly IReadOnlyList<string> ServerInfoQueries = new[] { EngineEdition, EngineEditionWithLock, ServerProperties, ServerPropertiesWithLock };

        /// <summary>
        /// Queries for the engine edition only, which doesn't need the database service properties.
        /// </summary>
        public static readonly IReadOnlyList<string> EngineEditionQueries = new[] { ServerProperties, ServerPropertiesWithLock };

        public const string CheckDatabaseReadonly = @"EXEC sp_dboption '{0}', 'read only'";

        public const string GetDatabaseFilePathAndName = @"
DECLARE @filepath		nvarchar(260),
		@rc 			int

EXEC master.dbo.xp_instance_regread N'HKEY_LOCAL_MACHINE',N'Software\Microsoft\MSSQLServer\MSSQLServer',N'DefaultData', @filepath output, 'no_output' 

IF ((@filepath IS NOT NULL) AND (CHARINDEX(N'\', @filepath, len(@filepath)) = 0))
    SELECT @filepath = @filepath + N'\'

IF (@filepath IS NULL)
    SELECT	@filepath = [sdf].[physical_name]
	FROM	[master].[sys].[database_files] AS [sdf]
	WHERE	[file_id] = 1

SELECT @filepath AS FilePath
";

        public const string GetDatabaseLogPathAndName = @"
DECLARE @filepath		nvarchar(260),
		@rc 			int

EXEC master.dbo.xp_instance_regread N'HKEY_LOCAL_MACHINE',N'Software\Microsoft\MSSQLServer\MSSQLServer',N'DefaultLog', @filepath output, 'no_output' 

IF ((@filepath IS NOT NULL) AND (CHARINDEX(N'\', @filepath, len(@filepath)) = 0))
    SELECT @filepath = @filepath + N'\'

IF (@filepath IS NULL)
    SELECT	@filepath = [ldf].[physical_name]
	FROM	[master].[sys].[database_files] AS [ldf]
	WHERE	[file_id] = 2

SELECT @filepath AS FilePath
";
        public const string GetHostInfo = @"SELECT [host_platform], [host_distribution], [host_release], [host_service_pack_level], [host_sku], [os_language_version] FROM sys.dm_os_host_info";
        public const string GetHostWindowsVersion = @"SELECT windows_release FROM sys.dm_os_windows_info";
    }
}
