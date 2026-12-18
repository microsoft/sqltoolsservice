//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.Dac;
using Microsoft.SqlServer.Dac.Compare;
using Microsoft.SqlServer.Dac.Model;
using Microsoft.SqlTools.SqlCore.SchemaCompare.Contracts;
using Microsoft.SqlTools.Utility;

namespace Microsoft.SqlTools.SqlCore.SchemaCompare
{

    /// <summary>
    /// Internal class for utilities shared between multiple schema compare operations
    /// </summary>
    internal static class SchemaCompareUtils
    {
        private static readonly Regex ExcessWhitespaceRegex = new Regex(" {2,}", RegexOptions.Compiled);

        private const int MaxAddedReasons = 10;

        /// <summary>
        /// Adds the reasons DacFx recorded on <paramref name="comparisonResult"/> to <paramref name="message"/>, the error of
        /// a failed Generate Script or Publish. DacFx builds the deployment plan during Compare; when it can't,
        /// the compare still succeeds but Generate Script and Publish are refused with only "...is not possible for this
        /// comparison result.", and the reason is a message on the result. When an element of the source or target model
        /// has a validation error, such as a project's user whose login is in a database reference that wasn't loaded,
        /// that message is just "Cannot generate deployment plan due to an internal error.", so the models' validation
        /// errors are added as well. Reasons already in <paramref name="message"/> aren't repeated.
        /// </summary>
        internal static string AddReasonsFromComparisonResult(string message, SchemaComparisonResult comparisonResult)
        {
            if (comparisonResult == null)
            {
                return message;
            }

            var comparisonMessages = comparisonResult.GetErrors().ToList();
            return AddReasons(
                message,
                comparisonMessages.Where(m => m.MessageType == DacMessageType.Error).Select(m => m.Message),
                Deferred(() => GetValidationErrors(comparisonResult.SourceModel))
                    .Concat(Deferred(() => GetValidationErrors(comparisonResult.TargetModel))),
                comparisonMessages.Where(m => m.MessageType == DacMessageType.Warning).Select(m => m.Message));
        }

        /// <summary>
        /// Adds up to ten reasons to <paramref name="message"/>: errors first, then the models' validation errors,
        /// which explain "Cannot generate deployment plan due to an internal error.", then warnings, such as possible
        /// data loss on a table, which don't stop an operation on their own. A source is read only while there's room
        /// for its reasons, so the models aren't validated when the errors already fill the list.
        /// </summary>
        internal static string AddReasons(string message, IEnumerable<string> errors, IEnumerable<string> validationErrors, IEnumerable<string> warnings)
        {
            List<string> reasons = errors
                .Concat(validationErrors)
                .Concat(warnings)
                .Where(reason => !string.IsNullOrWhiteSpace(reason) && (message == null || !message.Contains(reason)))
                .Distinct()
                .Take(MaxAddedReasons)
                .ToList();

            return reasons.Count == 0
                ? message
                : string.Join(Environment.NewLine, new[] { message }.Concat(reasons).Where(line => !string.IsNullOrEmpty(line)));
        }

        private static IEnumerable<string> Deferred(Func<IEnumerable<string>> getReasons)
        {
            foreach (string reason in getReasons())
            {
                yield return reason;
            }
        }

        /// <summary>
        /// Returns the validation errors of a model built from scripts. A model read from a database is read-only, so
        /// validating it throws, and it has nothing to add.
        /// </summary>
        private static IEnumerable<string> GetValidationErrors(TSqlModel model)
        {
            if (model == null)
            {
                return Enumerable.Empty<string>();
            }

            try
            {
                return model.Validate().Where(m => m.MessageType == DacMessageType.Error).Select(m => m.ToString()).ToList();
            }
            catch (Exception e)
            {
                Logger.Verbose($"Schema compare could not validate a model to explain a failed operation: {e.Message}");
                return Enumerable.Empty<string>();
            }
        }

        /// <summary>
        /// Applies an operation to every item, retrying failures after successful items have
        /// changed dependency state. Stops when a pass makes no progress so permanently blocked
        /// items cannot cause unbounded recursion.
        /// </summary>
        internal static bool ApplyToAllWithRetries<T>(
            IEnumerable<T> items,
            Func<T, bool> tryApply,
            Action throwIfCancellationRequested = null)
        {
            var pendingItems = new List<T>(items);

            while (pendingItems.Count > 0)
            {
                throwIfCancellationRequested?.Invoke();
                var failedItems = new List<T>();

                foreach (T item in pendingItems)
                {
                    throwIfCancellationRequested?.Invoke();
                    if (!tryApply(item))
                    {
                        failedItems.Add(item);
                    }
                }

                if (failedItems.Count == 0)
                {
                    return true;
                }

                if (failedItems.Count == pendingItems.Count)
                {
                    return false;
                }

                pendingItems = failedItems;
            }

            return true;
        }

        internal static DiffEntry CreateDiffEntry(SchemaDifference difference, DiffEntry parent, SchemaComparisonResult schemaComparisonResult)
        {
            if (difference == null)
            {
                return null;
            }

            var diffEntry = new DiffEntry();
            diffEntry.HasDetails = true;
            diffEntry.UpdateAction = difference.UpdateAction;
            diffEntry.DifferenceType = difference.DifferenceType;
            diffEntry.Name = difference.Name;
            diffEntry.Included = difference.Included;

            if (difference.SourceObject != null)
            {
                diffEntry.SourceValue = difference.SourceObject.Name.Parts.ToArray();
                var sourceType = new SchemaComparisonExcludedObjectId(difference.SourceObject.ObjectType, difference.SourceObject.Name);
                diffEntry.SourceObjectType = sourceType.TypeName;

            }
            if (difference.TargetObject != null)
            {
                diffEntry.TargetValue = difference.TargetObject.Name.Parts.ToArray();
                var targetType = new SchemaComparisonExcludedObjectId(difference.TargetObject.ObjectType, difference.TargetObject.Name);
                diffEntry.TargetObjectType = targetType.TypeName;
            }

            if (difference.DifferenceType == SchemaDifferenceType.Object)
            {
                // DacFx's GetDiffEntry{Source,Target}Script returns the standalone script for a
                // difference that owns one (e.g. ALTER TABLE ... ADD CONSTRAINT for a SqlDwUnified
                // constraint) and empty for a child scripted inline in its parent's CREATE. STS
                // renders whatever DacFx returns.
                if (difference.SourceObject != null)
                {
                    string sourceScript = schemaComparisonResult.GetDiffEntrySourceScript(difference);
                    if (sourceScript != null)
                    {
                        diffEntry.SourceScript = FormatScript(sourceScript);
                    }
                }
                if (difference.TargetObject != null)
                {
                    string targetScript = schemaComparisonResult.GetDiffEntryTargetScript(difference);
                    if (targetScript != null)
                    {
                        diffEntry.TargetScript = FormatScript(targetScript);
                    }
                }
            }

            diffEntry.Children = new List<DiffEntry>();

            foreach (SchemaDifference child in difference.Children)
            {
                diffEntry.Children.Add(CreateDiffEntry(child, diffEntry, schemaComparisonResult));
            }

            return diffEntry;
        }

        /// <summary>
        /// Creates identity and inclusion data for initial results and checkbox responses.
        /// Scripts and descendants are loaded separately when details are requested.
        /// </summary>
        internal static DiffEntry CreateDiffEntrySummary(SchemaDifference difference)
        {
            if (difference == null)
            {
                return null;
            }

            var diffEntry = new DiffEntry
            {
                HasDetails = false,
                UpdateAction = difference.UpdateAction,
                DifferenceType = difference.DifferenceType,
                Name = difference.Name,
                Included = difference.Included,
                Children = new List<DiffEntry>()
            };

            if (difference.SourceObject != null)
            {
                diffEntry.SourceValue = difference.SourceObject.Name.Parts.ToArray();
                diffEntry.SourceObjectType = new SchemaComparisonExcludedObjectId(
                    difference.SourceObject.ObjectType,
                    difference.SourceObject.Name).TypeName;
            }

            if (difference.TargetObject != null)
            {
                diffEntry.TargetValue = difference.TargetObject.Name.Parts.ToArray();
                diffEntry.TargetObjectType = new SchemaComparisonExcludedObjectId(
                    difference.TargetObject.ObjectType,
                    difference.TargetObject.Name).TypeName;
            }

            return diffEntry;
        }

        internal static SchemaComparisonExcludedObjectId CreateExcludedObject(SchemaCompareObjectId sourceObj)
        {
            try
            {
                if (sourceObj == null || sourceObj.NameParts == null || string.IsNullOrEmpty(sourceObj.SqlObjectType))
                {
                    return null;
                }
                var id = new ObjectIdentifier(sourceObj.NameParts);
                var excludedObjId = new SchemaComparisonExcludedObjectId(sourceObj.SqlObjectType, id);
                return excludedObjId;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        internal static SchemaCompareEndpoint CreateSchemaCompareEndpoint(SchemaCompareEndpointInfo endpointInfo, ISchemaCompareConnectionProvider connectionProvider)
        {
            switch (endpointInfo.EndpointType)
            {
                case SchemaCompareEndpointType.Project:
                    {
                        // When the host can resolve the project's references, load them and substitute its SQLCMD variables,
                        // so referenced objects resolve and [$(OtherDb)] compares equal to the variable's value.
                        SchemaCompareProjectReferences references =
                            (connectionProvider as ISchemaCompareProjectReferenceProvider)?.GetProjectReferences(endpointInfo.ProjectFilePath);
                        if (references != null && (references.DatabaseReferences.Length > 0 || references.SqlCmdVariables.Count > 0))
                        {
                            return new SchemaCompareProjectEndpoint(
                                endpointInfo.ProjectFilePath,
                                endpointInfo.TargetScripts,
                                endpointInfo.DataSchemaProvider,
                                references.DatabaseReferences,
                                references.SqlCmdVariables.ToDictionary(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase),
                                endpointInfo.ExtractTarget ?? DacExtractTarget.SchemaObjectType);
                        }

                        return endpointInfo?.ExtractTarget != null
                            ? new SchemaCompareProjectEndpoint(endpointInfo.ProjectFilePath, endpointInfo.TargetScripts, endpointInfo.DataSchemaProvider, (DacExtractTarget)endpointInfo?.ExtractTarget)
                            : new SchemaCompareProjectEndpoint(endpointInfo.ProjectFilePath, endpointInfo.TargetScripts, endpointInfo.DataSchemaProvider);
                    }
                case SchemaCompareEndpointType.Dacpac:
                    {
                        return new SchemaCompareDacpacEndpoint(endpointInfo.PackageFilePath);
                    }
                case SchemaCompareEndpointType.Database:
                    {
                        string connectionString = connectionProvider.GetConnectionString(endpointInfo);
                        IUniversalAuthProvider authProvider = connectionProvider.GetAuthProvider(endpointInfo);

                        return authProvider != null
                            ? new SchemaCompareDatabaseEndpoint(connectionString, authProvider)
                            : new SchemaCompareDatabaseEndpoint(connectionString);
                    }
                default:
                    {
                        throw new NotSupportedException(string.Format("Endpoint Type {0} is not supported", endpointInfo.EndpointType));
                    }
            }
        }

        internal static string RemoveExcessWhitespace(string script)
        {
            if (script != null)
            {
                // remove leading and trailing whitespace
                script = script.Trim();
                // replace all multiple spaces with single space
                script = ExcessWhitespaceRegex.Replace(script, " ");
            }
            return script;
        }

        internal static string FormatScript(string script)
        {
            script = RemoveExcessWhitespace(script);
            if (!string.IsNullOrWhiteSpace(script) && !script.Equals("null"))
            {
                script += Environment.NewLine + "GO";
            }
            return script;
        }
    }
}
