//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.SqlTools.ServiceLayer.SqlProjects;
using Microsoft.SqlTools.ServiceLayer.SqlProjects.Contracts;
using Microsoft.SqlTools.ServiceLayer.Test.Common.RequestContextMocking;
using Microsoft.SqlTools.ServiceLayer.Utility;
using NUnit.Framework;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.SqlProjects
{
    /// <summary>
    /// microsoft/vscode-mssql#23320: None items included with a wildcard pattern show the files they match.
    /// </summary>
    public class NoneItemGlobTests
    {
        private string projectFolder = string.Empty;

        [SetUp]
        public void SetUp()
        {
            projectFolder = Path.Combine(Path.GetTempPath(), nameof(NoneItemGlobTests), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(projectFolder);
            WriteFile(@"Tables\T.sql", "CREATE TABLE [dbo].[T] ([Id] INT NOT NULL);");
            WriteFile(@"Scripts\Script.PreDeployment.sql");
            WriteFile(@"Scripts\Script.PostDeployment.sql");
            WriteFile(@"Scripts\Pre-Deployment\a.sql");
            WriteFile(@"Scripts\Pre-Deployment\sub\b.sql");
            WriteFile(@"Scripts\Pre-Deployment\notes.txt");
            WriteFile(@"Scripts\Post-Deployment\c.sql");
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                Directory.Delete(projectFolder, recursive: true);
            }
            catch (IOException)
            {
                // Best effort; the folder is under the temp directory.
            }
        }

        /// <summary>
        /// The project from the issue: deployment helper scripts are removed from the build and kept as None items with **\*.sql.
        /// </summary>
        [Test]
        public async Task ProjectModelListsTheFilesThatARecursivePatternMatches()
        {
            GetProjectModelResult model = await GetProjectModel(@"**\*.sql");

            CollectionAssert.AreEquivalent(new[]
            {
                @"Scripts\Pre-Deployment\a.sql",
                @"Scripts\Pre-Deployment\sub\b.sql",
                @"Scripts\Post-Deployment\c.sql",
            }, model.NoneItems, "None items");
            Assert.IsFalse(model.Folders.Any(folder => folder.Contains('*')), "No folder named after the pattern: " + string.Join(", ", model.Folders));
            CollectionAssert.IsSubsetOf(new[] { @"Scripts\Pre-Deployment", @"Scripts\Pre-Deployment\sub", @"Scripts\Post-Deployment" }, model.Folders,
                "The project tree needs the folder of every item");
            CollectionAssert.AreEquivalent(new[] { @"Tables\T.sql" }, model.SqlObjectScripts, "The removed scripts aren't built");
        }

        /// <summary>
        /// With *.sql, only the files directly in the folder are None items; DacFx still builds the script in the subfolder.
        /// </summary>
        [Test]
        public async Task ProjectModelListsTheFilesThatASingleFolderPatternMatches()
        {
            GetProjectModelResult model = await GetProjectModel("*.sql");

            CollectionAssert.AreEquivalent(new[] { @"Scripts\Pre-Deployment\a.sql", @"Scripts\Post-Deployment\c.sql" }, model.NoneItems, "None items");
            CollectionAssert.AreEquivalent(new[] { @"Scripts\Pre-Deployment\sub\b.sql", @"Tables\T.sql" }, model.SqlObjectScripts, "SQL object scripts");
            Assert.IsFalse(model.Folders.Any(folder => folder.Contains('*')), "No folder named after the pattern: " + string.Join(", ", model.Folders));
        }

        /// <summary>
        /// Deleting a None item that a pattern matches deletes the file, as it does for an item listed by name.
        /// </summary>
        [Test]
        public async Task DeletingAGlobMatchedNoneItemDeletesTheFile()
        {
            string projectPath = WriteProject(@"**\*.sql");
            SqlProjectsService service = new();

            var delete = new MockRequest<ResultStatus>();
            await service.HandleDeleteNoneItemRequest(new SqlProjectScriptParams() { ProjectUri = projectPath, Path = @"Scripts\Pre-Deployment\a.sql" }, delete.Object);
            delete.AssertSuccess(nameof(SqlProjectsService.HandleDeleteNoneItemRequest));

            Assert.IsFalse(File.Exists(Path.Combine(projectFolder, "Scripts", "Pre-Deployment", "a.sql")), "The file is deleted");
            Assert.IsTrue(File.Exists(Path.Combine(projectFolder, "Scripts", "Pre-Deployment", "sub", "b.sql")), "Other files stay");
            StringAssert.Contains(@"<None Include=""Scripts\Pre-Deployment\**\*.sql"" />", File.ReadAllText(projectPath), "The pattern stays in the .sqlproj");

            var model = new MockRequest<GetProjectModelResult>();
            await service.HandleGetProjectModelRequest(new SqlProjectParams() { ProjectUri = projectPath }, model.Object);
            model.AssertSuccess(nameof(SqlProjectsService.HandleGetProjectModelRequest));
            CollectionAssert.DoesNotContain(model.Result.NoneItems, @"Scripts\Pre-Deployment\a.sql");
            await Close(service, projectPath);
        }

        [Test]
        public void IsOnlyInNoneItemGlob_IsFalseForAnItemListedByName()
        {
            string[] items = { @"Scripts\Pre-Deployment\a.sql", @"Scripts\Pre-Deployment\**\*.sql" };

            Assert.IsFalse(SqlProjectsService.IsOnlyInNoneItemGlob(projectFolder, items, @"Scripts\Pre-Deployment\a.sql"), "listed by name");
            Assert.IsTrue(SqlProjectsService.IsOnlyInNoneItemGlob(projectFolder, items, "Scripts/Pre-Deployment/sub/b.sql"), "matched by the pattern");
            Assert.IsFalse(SqlProjectsService.IsOnlyInNoneItemGlob(projectFolder, items, @"Tables\T.sql"), "not a None item");

            // '[' isn't an MSBuild wildcard, so this is an item listed by name and goes through DacFx
            Assert.IsFalse(SqlProjectsService.IsOnlyInNoneItemGlob(projectFolder, new[] { @"Docs\[draft].md" }, @"Docs\[draft].md"), "'[' in a name");
        }

        [Test]
        public void ExpandItemGlob_MatchesMSBuildWildcards()
        {
            CollectionAssert.AreEquivalent(new[] { @"Scripts\Pre-Deployment\a.sql", @"Scripts\Pre-Deployment\sub\b.sql" },
                SqlProjectsService.ExpandItemGlob(projectFolder, @"Scripts\Pre-Deployment\**\*.sql"), @"**\*.sql");
            CollectionAssert.AreEquivalent(new[] { @"Scripts\Pre-Deployment\a.sql", @"Scripts\Pre-Deployment\notes.txt", @"Scripts\Pre-Deployment\sub\b.sql" },
                SqlProjectsService.ExpandItemGlob(projectFolder, @"Scripts\Pre-Deployment\**"), "a trailing ** matches every file below");
            CollectionAssert.AreEquivalent(new[] { @"Scripts\Pre-Deployment\a.sql" },
                SqlProjectsService.ExpandItemGlob(projectFolder, "Scripts/Pre-Deployment/?.sql"), "? and forward slashes");
            CollectionAssert.AreEquivalent(new[] { @"Scripts\Pre-Deployment\a.sql", @"Scripts\Post-Deployment\c.sql" },
                SqlProjectsService.ExpandItemGlob(projectFolder, @"Scripts\*\*.sql"), "* in a folder name matches one folder");
            CollectionAssert.AreEquivalent(new[] { @"Scripts\Pre-Deployment\sub\b.sql" },
                SqlProjectsService.ExpandItemGlob(projectFolder, @"**\sub\*.sql"), "** at the start");
        }

        [Test]
        public void ExpandItemGlob_ReadsAFileNameOfStarDotStarAsEveryFile()
        {
            // Same results as MSBuild (dotnet msbuild -getItem, SDK 10.0.405) for these files
            WriteFile(@"Docs\README");
            WriteFile(@"Docs\guide");
            WriteFile(@"Docs\guide.md");
            WriteFile(@"Docs\Sub\NOTICE");

            CollectionAssert.AreEquivalent(new[] { @"Docs\README", @"Docs\guide", @"Docs\guide.md" },
                SqlProjectsService.ExpandItemGlob(projectFolder, @"Docs\*.*"), @"*.* includes names without a dot");
            CollectionAssert.AreEquivalent(new[] { @"Docs\README", @"Docs\guide", @"Docs\guide.md", @"Docs\Sub\NOTICE" },
                SqlProjectsService.ExpandItemGlob(projectFolder, @"Docs\**\*.*"), @"**\*.*");
            CollectionAssert.AreEquivalent(new[] { @"Docs\guide.md" },
                SqlProjectsService.ExpandItemGlob(projectFolder, @"Docs\g*.*"), "only a whole *.* matches names without a dot");
        }

        [Test]
        public void ExpandItemGlob_MatchesNothingOutsideTheProjectFolder()
        {
            CollectionAssert.IsEmpty(SqlProjectsService.ExpandItemGlob(projectFolder, @"..\**\*.sql"));
            CollectionAssert.IsEmpty(SqlProjectsService.ExpandItemGlob(projectFolder, Path.Combine(Path.GetTempPath(), "*.sql")));
            CollectionAssert.IsEmpty(SqlProjectsService.ExpandItemGlob(projectFolder, @"Missing\*.sql"));
            CollectionAssert.IsEmpty(SqlProjectsService.ExpandItemGlob(projectFolder, @"\Scripts\**\*.sql"), "rooted with a backslash");
            CollectionAssert.IsEmpty(SqlProjectsService.ExpandItemGlob(projectFolder, "/Scripts/**/*.sql"), "rooted with a slash");
        }

        [Test]
        public void ExpandItemGlob_TreatsABracketAsPartOfTheName()
        {
            WriteFile(@"Scripts\[old].sql");

            CollectionAssert.AreEqual(new[] { @"Scripts\[old].sql" }, SqlProjectsService.ExpandItemGlob(projectFolder, @"Scripts\[old].sql"));
        }

        [Test]
        public void ExpandNoneItemGlobs_KeepsLiteralItemsAndSkipsScriptsListedElsewhere()
        {
            (string[] noneItems, string[] folders) = SqlProjectsService.ExpandNoneItemGlobs(
                projectFolder,
                new[] { @"Scripts\**\*.sql", "Settings.json", @"Scripts\Pre-Deployment\a.sql", @"Scripts\*-Deployment\*.sql" },
                new[] { "Scripts", @"Scripts\**", "Tables", @"Tables\[Archive]" },
                new[] { @"Scripts\Script.PreDeployment.sql", @"Scripts\Script.PostDeployment.sql" });

            CollectionAssert.AreEquivalent(new[]
            {
                "Settings.json",
                @"Scripts\Pre-Deployment\a.sql",
                @"Scripts\Pre-Deployment\sub\b.sql",
                @"Scripts\Post-Deployment\c.sql",
            }, noneItems, "Each file once, and the deployment scripts stay deployment scripts");
            CollectionAssert.AreEquivalent(new[]
            {
                "Scripts",
                "Tables",
                @"Tables\[Archive]",
                @"Scripts\Pre-Deployment",
                @"Scripts\Pre-Deployment\sub",
                @"Scripts\Post-Deployment",
            }, folders);
        }

        [Test]
        public void ExpandNoneItemGlobs_ListsANoneItemWithABracketOnlyWhenTheFileExists()
        {
            // The model has always left None items with a '[' out, and vscode-mssql's tree expects no node for
            // "Script[123].sql" when there's no such file. MSBuild reads '[' literally, so an existing file is listed.
            WriteFile(@"Docs\[draft].md");

            (string[] noneItems, string[] folders) = SqlProjectsService.ExpandNoneItemGlobs(
                projectFolder,
                new[] { "Script[123].sql", "data[a-z].txt", @"Docs\[draft].md" },
                new[] { "Docs" },
                Array.Empty<string>());

            CollectionAssert.AreEquivalent(new[] { @"Docs\[draft].md" }, noneItems);
            CollectionAssert.AreEquivalent(new[] { "Docs" }, folders);
        }

        private async Task<GetProjectModelResult> GetProjectModel(string pattern)
        {
            string projectPath = WriteProject(pattern);
            SqlProjectsService service = new();
            var request = new MockRequest<GetProjectModelResult>();
            await service.HandleGetProjectModelRequest(new SqlProjectParams() { ProjectUri = projectPath }, request.Object);
            request.AssertSuccess(nameof(SqlProjectsService.HandleGetProjectModelRequest));
            await Close(service, projectPath);
            return request.Result;
        }

        private static async Task Close(SqlProjectsService service, string projectPath)
        {
            var close = new MockRequest<ResultStatus>();
            await service.HandleCloseSqlProjectRequest(new SqlProjectParams() { ProjectUri = projectPath }, close.Object);
            close.AssertSuccess(nameof(SqlProjectsService.HandleCloseSqlProjectRequest));
        }

        private string WriteProject(string pattern)
        {
            string projectPath = Path.Combine(projectFolder, "P.sqlproj");
            File.WriteAllText(projectPath, $@"<Project DefaultTargets=""Build"">
  <Sdk Name=""Microsoft.Build.Sql"" Version=""2.3.0"" />
  <PropertyGroup>
    <Name>P</Name>
    <DSP>Microsoft.Data.Tools.Schema.Sql.Sql160DatabaseSchemaProvider</DSP>
  </PropertyGroup>
  <ItemGroup>
    <PreDeploy Include=""Scripts\Script.PreDeployment.sql"" />
    <PostDeploy Include=""Scripts\Script.PostDeployment.sql"" />
    <Build Remove=""Scripts\Pre-Deployment\{pattern}"" />
    <Build Remove=""Scripts\Post-Deployment\{pattern}"" />
    <None Include=""Scripts\Pre-Deployment\{pattern}"" />
    <None Include=""Scripts\Post-Deployment\{pattern}"" />
  </ItemGroup>
</Project>");
            return projectPath;
        }

        private void WriteFile(string relativePath, string text = "PRINT 1;")
        {
            string path = Path.Combine(new[] { projectFolder }.Concat(relativePath.Split('\\')).ToArray());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
    }
}
