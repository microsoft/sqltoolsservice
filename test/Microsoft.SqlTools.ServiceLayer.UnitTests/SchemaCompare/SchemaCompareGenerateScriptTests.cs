//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

        [Test]
        public void AddReasons_ListsErrorsAndValidationErrorsBeforeWarnings()
        {
            // A comparison with many tables can carry a possible-data-loss warning for each. They mustn't push
            // out the validation error that says why the deployment plan couldn't be built.
            string[] warnings = Enumerable.Range(1, 11)
                .Select(i => $"The column [dbo].[Table{i}].[Notes] is being dropped, data loss could occur.")
                .ToArray();
            string validationError = "Error SQL71501: User: [AppUser] has an unresolved reference to Login [AppLogin].";

            string result = SchemaCompareUtils.AddReasons(
                "Generate script is not possible for this comparison result.",
                new[] { "Cannot generate deployment plan due to an internal error." },
                new[] { validationError },
                warnings);

            Assert.That(result.Split(Environment.NewLine), Is.EqualTo(new[]
            {
                "Generate script is not possible for this comparison result.",
                "Cannot generate deployment plan due to an internal error.",
                validationError,
            }.Concat(warnings.Take(8))));
        }

        [Test]
        public void AddReasons_DoesNotReadValidationErrorsOrWarningsWhenErrorsFillTheList()
        {
            string[] errors = Enumerable.Range(1, 10).Select(i => $"Error {i}").ToArray();

            string result = SchemaCompareUtils.AddReasons("Publish failed.", errors, NotRead(), NotRead());

            Assert.That(result.Split(Environment.NewLine), Is.EqualTo(new[] { "Publish failed." }.Concat(errors)));

            static IEnumerable<string> NotRead()
            {
                Assert.Fail("Validating the models isn't needed when there's no room left for their errors");
                yield break;
            }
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
