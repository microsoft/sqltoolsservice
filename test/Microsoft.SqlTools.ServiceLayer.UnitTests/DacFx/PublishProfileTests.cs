//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.SqlServer.Dac;
using Microsoft.SqlTools.ServiceLayer.DacFx;
using Microsoft.SqlTools.ServiceLayer.DacFx.Contracts;
using Microsoft.SqlTools.ServiceLayer.Test.Common.RequestContextMocking;
using Microsoft.SqlTools.ServiceLayer.Utility;
using Microsoft.SqlTools.SqlCore.DacFx.Contracts;
using NUnit.Framework;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.DacFx
{
    /// <summary>
    /// A publish profile saved by the service must load with the options it was saved with
    /// (https://github.com/microsoft/vscode-mssql/issues/22996).
    /// </summary>
    [TestFixture]
    public class PublishProfileTests
    {
        private static readonly string[] OptionsThatProfilesDefaultDifferently =
        {
            nameof(DacDeployOptions.AllowDropBlockingAssemblies),
            nameof(DacDeployOptions.AllowIncompatiblePlatform),
            nameof(DacDeployOptions.DropObjectsNotInSource),
            nameof(DacDeployOptions.DropPermissionsNotInSource),
            nameof(DacDeployOptions.DropRoleMembersNotInSource),
            nameof(DacDeployOptions.IgnoreKeywordCasing),
            nameof(DacDeployOptions.IgnoreSemicolonBetweenStatements),
        };

        private string folder;

        [SetUp]
        public void CreateFolder()
        {
            folder = Path.Combine(Path.GetTempPath(), "PublishProfileTests", Guid.NewGuid().ToString());
            Directory.CreateDirectory(folder);
        }

        [TearDown]
        public void DeleteFolder()
        {
            Directory.Delete(folder, true);
        }

        [Test]
        public async Task SavedProfileWithDefaultPublishOptionsLoadsWithTheSameOptions()
        {
            // The publish dialog starts from these, so Drop objects not in source is off.
            DeploymentOptions saved = DeploymentOptions.GetDefaultPublishOptions();
            Assert.That(saved.BooleanOptionsDictionary[nameof(DacDeployOptions.DropObjectsNotInSource)].Value, Is.False);

            DeploymentOptions loaded = await SaveAndLoad(saved);

            foreach (string option in OptionsThatProfilesDefaultDifferently)
            {
                Assert.That(
                    loaded.BooleanOptionsDictionary[option].Value,
                    Is.EqualTo(saved.BooleanOptionsDictionary[option].Value),
                    $"{option} changed after saving and loading the profile");
            }
        }

        [Test]
        public async Task SavedProfileWithEveryOverriddenOptionFlippedLoadsWithTheSameOptions()
        {
            DeploymentOptions saved = DeploymentOptions.GetDefaultPublishOptions();
            foreach (string option in OptionsThatProfilesDefaultDifferently)
            {
                saved.BooleanOptionsDictionary[option].Value = !saved.BooleanOptionsDictionary[option].Value;
            }

            DeploymentOptions loaded = await SaveAndLoad(saved);

            foreach (string option in OptionsThatProfilesDefaultDifferently)
            {
                Assert.That(
                    loaded.BooleanOptionsDictionary[option].Value,
                    Is.EqualTo(saved.BooleanOptionsDictionary[option].Value),
                    $"{option} changed after saving and loading the profile");
            }
        }

        [Test]
        public async Task SavedProfileWritesEachOverriddenOptionOnceAndKeepsTheOthers()
        {
            DeploymentOptions saved = DeploymentOptions.GetDefaultPublishOptions();
            saved.BooleanOptionsDictionary[nameof(DacDeployOptions.AllowIncompatiblePlatform)].Value = true;
            saved.BooleanOptionsDictionary[nameof(DacDeployOptions.BlockOnPossibleDataLoss)].Value = false;
            string profilePath = await Save(saved);

            XDocument profile = XDocument.Load(profilePath);
            XNamespace ns = profile.Root.Name.Namespace;
            XElement propertyGroup = profile.Root.Element(ns + "PropertyGroup");
            foreach (string option in OptionsThatProfilesDefaultDifferently)
            {
                Assert.That(propertyGroup.Elements(ns + option).Count(), Is.EqualTo(1), $"{option} should be written once");
            }
            Assert.That(propertyGroup.Element(ns + nameof(DacDeployOptions.AllowIncompatiblePlatform)).Value, Is.EqualTo("True"));
            Assert.That(propertyGroup.Element(ns + nameof(DacDeployOptions.DropObjectsNotInSource)).Value, Is.EqualTo("False"));
            Assert.That(propertyGroup.Element(ns + nameof(DacDeployOptions.BlockOnPossibleDataLoss)).Value, Is.EqualTo("False"));
            Assert.That(propertyGroup.Element(ns + "TargetDatabaseName").Value, Is.EqualTo("testDb"));
            Assert.That(
                profile.Root.Descendants(ns + "SqlCmdVariable").Single().Attribute("Include").Value,
                Is.EqualTo("testvar"));
        }

        private async Task<string> Save(DeploymentOptions options)
        {
            string profilePath = Path.Combine(folder, "test.publish.xml");
            var request = new MockRequest<ResultStatus>();
            await new DacFxService().HandleSavePublishProfileRequest(
                new SavePublishProfileParams
                {
                    ProfilePath = profilePath,
                    DatabaseName = "testDb",
                    ConnectionString = string.Empty,
                    SqlCommandVariableValues = new Dictionary<string, string> { { "testvar", "testval" } },
                    DeploymentOptions = options,
                },
                request.Object);
            request.AssertSuccess(nameof(DacFxService.HandleSavePublishProfileRequest));
            return profilePath;
        }

        private async Task<DeploymentOptions> SaveAndLoad(DeploymentOptions options)
        {
            string profilePath = await Save(options);
            var request = new MockRequest<DacFxOptionsResult>();
            await new DacFxService().HandleGetOptionsFromProfileRequest(
                new GetOptionsFromProfileParams { ProfilePath = profilePath },
                request.Object);
            request.AssertSuccess(nameof(DacFxService.HandleGetOptionsFromProfileRequest));
            return request.Result.DeploymentOptions;
        }
    }
}
