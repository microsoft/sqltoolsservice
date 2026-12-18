//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System;
using System.IO;
using Microsoft.SqlServer.Dac;
using Microsoft.SqlServer.Dac.Model;
using Microsoft.SqlTools.SqlCore.DacFx.Contracts;
using Microsoft.SqlTools.SqlCore.SchemaCompare;
using Microsoft.SqlTools.SqlCore.SchemaCompare.Contracts;
using NUnit.Framework;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.SchemaCompare
{
    /// <summary>
    /// Generate Script for comparison results that DacFx won't script.
    /// </summary>
    public class SchemaCompareGenerateScriptTests
    {
        private string workingDirectory = string.Empty;

        [SetUp]
        public void SetUp()
        {
            workingDirectory = Path.Combine(Path.GetTempPath(), "SchemaCompareGenerateScriptTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workingDirectory);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                Directory.Delete(workingDirectory, recursive: true);
            }
            catch (IOException)
            {
                // Best effort; the folder is under the temp directory.
            }
        }

        /// <summary>
        /// microsoft/vscode-mssql#22950: with "Allow table recreation" off, a change that rebuilds a table stops DacFx from
        /// building a deployment plan, so it refuses Generate Script. The error must name the table and the option.
        /// </summary>
        [Test]
        public void GenerateScript_WhenATableMustBeRecreatedButRecreationIsNotAllowed_NamesTheTableAndTheOption()
        {
            // A column added between existing columns rebuilds the table.
            string source = SaveDacpac("Source", "CREATE TABLE [dbo].[Table1] ([Id] INT NOT NULL, [Added] INT NULL, [Existing] INT NULL);");
            string target = SaveDacpac("Target", "CREATE TABLE [dbo].[Table1] ([Id] INT NOT NULL, [Existing] INT NULL);");

            var options = new DeploymentOptions(DeploymentScenario.SchemaCompare);
            options.BooleanOptionsDictionary[nameof(DacDeployOptions.AllowTableRecreation)].Value = false;

            using var compare = new SchemaCompareOperation(new SchemaCompareParams
            {
                OperationId = Guid.NewGuid().ToString(),
                SourceEndpointInfo = new SchemaCompareEndpointInfo { EndpointType = SchemaCompareEndpointType.Dacpac, PackageFilePath = source },
                TargetEndpointInfo = new SchemaCompareEndpointInfo { EndpointType = SchemaCompareEndpointType.Dacpac, PackageFilePath = target },
                DeploymentOptions = options,
            }, connectionProvider: null);
            compare.Execute();
            Assert.IsTrue(compare.ComparisonResult.IsValid, "The compare itself succeeds.");

            using var generateScript = new SchemaCompareGenerateScriptOperation(
                new SchemaCompareGenerateScriptParams { OperationId = compare.OperationId, TargetDatabaseName = "Target" },
                compare.ComparisonResult);
            Assert.Catch(() => generateScript.Execute());
            StringAssert.Contains("[dbo].[Table1]", generateScript.ErrorMessage);
            StringAssert.Contains("AllowTableRecreation", generateScript.ErrorMessage);
        }

        private string SaveDacpac(string name, string script)
        {
            string dacpacPath = Path.Combine(workingDirectory, name + ".dacpac");
            using var model = new TSqlModel(SqlServerVersion.Sql160, new TSqlModelOptions());
            model.AddObjects(script);
            DacPackageExtensions.BuildPackage(dacpacPath, model, new PackageMetadata());
            return dacpacPath;
        }
    }
}
