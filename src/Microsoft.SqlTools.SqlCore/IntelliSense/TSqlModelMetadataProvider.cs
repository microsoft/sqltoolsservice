//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.SqlServer.Dac;
using Microsoft.SqlServer.Dac.Model;
using Microsoft.SqlServer.Management.SqlParser.Metadata;
using Microsoft.SqlServer.Management.SqlParser.MetadataProvider;

// SSDT counterpart: MetadataProvider/SchemaModelMetadataProvider.cs → TSqlModelMetadataProvider

namespace Microsoft.SqlTools.SqlCore.IntelliSense
{
    internal enum SqlObjectType { Table, View, StoredProcedure, ScalarFunction, TableValuedFunction, UserDefinedDataType, UserDefinedTableType }

    internal readonly struct QualifiedSqlObject : IEquatable<QualifiedSqlObject>
    {
        public readonly string SchemaName;
        public readonly string ObjectName;
        public readonly SqlObjectType ObjectType;

        public QualifiedSqlObject(string schemaName, string objectName, SqlObjectType objectType)
        {
            SchemaName = schemaName;
            ObjectName = objectName;
            ObjectType = objectType;
        }

        public bool Equals(QualifiedSqlObject other) =>
            ObjectType == other.ObjectType &&
            string.Equals(SchemaName, other.SchemaName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(ObjectName,  other.ObjectName,  StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is QualifiedSqlObject q && Equals(q);

        public override int GetHashCode() =>
            ((int)ObjectType * 31 + StringComparer.OrdinalIgnoreCase.GetHashCode(SchemaName)) * 31 +
            StringComparer.OrdinalIgnoreCase.GetHashCode(ObjectName);
    }

    /// <summary>
    /// <see cref="MetadataProviderBase"/> backed by a <see cref="TSqlModel"/>. Fully offline — no server connection.
    /// <para>
    /// The <see cref="TSqlModel"/> exposes two object scopes:<br/>
    /// - <c>DacQueryScopes.UserDefined</c>: objects from the project's .sql files.<br/>
    /// - <c>DacQueryScopes.BuiltIn</c>: <c>sys.*</c>, <c>INFORMATION_SCHEMA.*</c> and all other
    ///   system catalog objects embedded in the DacFx assembly.
    /// </para>
    /// <para>
    /// Metadata collections are lazy-loaded: schema collections are built on first access;
    /// object and column collections within each schema are built on first access.
    /// The source location index is built eagerly at construction to enable instant
    /// Go to Definition lookups without delays.
    /// </para>
    /// </summary>
    public sealed class TSqlModelMetadataProvider : MetadataProviderBase
    {
        private readonly TSqlModel _model;
        private readonly TSqlModelServer _server;
        private readonly Dictionary<string, SourceInformation> _sourceLocations;

        // Maps sourceName (file path) → set of tracked objects (Table/View/Proc/Func) in that file.
        // Used by UpdateForFileChange to compute per-object reset/add/remove operations.
        private readonly Dictionary<string, HashSet<QualifiedSqlObject>> _fileToObjects;

        // Key = schema-qualified object name (e.g. "dbo.Foo").
        // Value = map of source file path → definition count in that file.
        // Total count > 1 means genuinely duplicated — either the same file defines it twice,
        // or two or more distinct files each define it at least once.
        // Built in BuildSourceLocationIndex; patched incrementally in UpdateForFileChange.
        private readonly Dictionary<string, Dictionary<string, int>> _duplicates;

        // Serializes reads of _sourceLocations against concurrent UpdateForFileChange writes.
        private readonly object _sourceLock = new object();

        /// <summary>
        /// Initializes a new lazy provider from an already-loaded <paramref name="model"/>.
        /// </summary>
        public TSqlModelMetadataProvider(TSqlModel model, string databaseName)
        {
            if (model == null)
                throw new ArgumentNullException(nameof(model));
            if (string.IsNullOrEmpty(databaseName))
                throw new ArgumentNullException(nameof(databaseName));

            _model = model;
            _server = new TSqlModelServer(model, databaseName);
            _fileToObjects = new Dictionary<string, HashSet<QualifiedSqlObject>>(StringComparer.OrdinalIgnoreCase);
            _duplicates = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            _sourceLocations = BuildSourceLocationIndex();
        }

        /// <summary>
        /// Builds the source location index by scanning all user-defined objects in the model.
        /// Called eagerly during construction to enable instant Go to Definition responses.
        /// </summary>
        private Dictionary<string, SourceInformation> BuildSourceLocationIndex()
        {
            var index = new Dictionary<string, SourceInformation>(StringComparer.OrdinalIgnoreCase);

            foreach (TSqlObject obj in _model.GetObjects(DacQueryScopes.UserDefined))
            {
                if (obj.Name?.Parts == null)
                    continue;

                string qualifiedName = string.Join(".", obj.Name.Parts);
                SourceInformation? sourceInfo = obj.GetSourceInformation();

                if (sourceInfo?.SourceName != null)
                {
                    index[qualifiedName] = sourceInfo;

                    // Count occurrences per file: same file defining same object twice → count = 2 → duplicate.
                    if (!_duplicates.TryGetValue(qualifiedName, out Dictionary<string, int>? fileCounts))
                        _duplicates[qualifiedName] = fileCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    fileCounts.TryGetValue(sourceInfo.SourceName, out int existing2);
                    fileCounts[sourceInfo.SourceName] = existing2 + 1;

                    // Track all incrementally-managed object types per source file.
                    if (obj.Name.Parts.Count >= 2 && TryGetSqlObjectType(obj.ObjectType, out SqlObjectType sqlType))
                    {
                        string sourceName = sourceInfo.SourceName;
                        if (!_fileToObjects.TryGetValue(sourceName, out HashSet<QualifiedSqlObject>? set))
                        {
                            set = new HashSet<QualifiedSqlObject>();
                            _fileToObjects[sourceName] = set;
                        }
                        set.Add(new QualifiedSqlObject(obj.Name.Parts[0], obj.Name.Parts[1], sqlType));
                    }
                }
            }

            return index;
        }

        /// <summary>
        /// Retrieves source file information for a schema-qualified object name.
        /// </summary>
        /// <param name="qualifiedName">Schema-qualified name (e.g., "dbo.Orders").</param>
        /// <param name="sourceInfo">Source information if found; otherwise null.</param>
        /// <returns>True if source information was found; otherwise false.</returns>
        public bool TryGetSourceInformation(string qualifiedName, out SourceInformation? sourceInfo)
        {
            lock (_sourceLock)
            {
                return _sourceLocations.TryGetValue(qualifiedName, out sourceInfo);
            }
        }

        /// <summary>
        /// Incrementally updates the provider after a SQL file in a project is saved or deleted.
        /// Must be called AFTER <c>model.AddOrUpdateObjects</c> or <c>model.DeleteObjects</c>.
        /// </summary>
        /// <param name="sourceName">Canonical file path passed to DacFx (must match the path used during initial load).</param>
        /// <param name="deleted">True when the file was deleted (<c>DeleteObjects</c> was called).</param>
        public void UpdateForFileChange(string sourceName, bool deleted)
        {
            // ── Step 1: Compute old and new object sets; collect source info and counts in one scan ─
            HashSet<QualifiedSqlObject> oldSet =
                _fileToObjects.TryGetValue(sourceName, out HashSet<QualifiedSqlObject>? existing)
                    ? existing
                    : new HashSet<QualifiedSqlObject>();

            HashSet<QualifiedSqlObject> newSet;
            // qualName → SourceInformation for this file (last-write-wins, used for Go-to-Def)
            var newSourceLocations = new Dictionary<string, SourceInformation>(StringComparer.OrdinalIgnoreCase);
            // qualName → occurrence count in this file (for duplicate detection)
            var newCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            // Seeds for the dependency-invalidation BFS in Step 2b (populated only for non-deleted updates).
            var bfsSeeds = new List<TSqlObject>();

            if (deleted)
            {
                newSet = new HashSet<QualifiedSqlObject>();
            }
            else
            {
                newSet = new HashSet<QualifiedSqlObject>();
                foreach (TSqlObject obj in _model.GetObjects(DacQueryScopes.UserDefined))
                {
                    if (obj.Name?.Parts == null) continue;
                    SourceInformation? si = obj.GetSourceInformation();
                    if (si?.SourceName == null ||
                        !string.Equals(si.SourceName, sourceName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string qualName = string.Join(".", obj.Name.Parts);
                    newSourceLocations[qualName] = si;
                    newCounts.TryGetValue(qualName, out int c);
                    newCounts[qualName] = c + 1;

                    if (obj.Name.Parts.Count >= 2 && TryGetSqlObjectType(obj.ObjectType, out SqlObjectType sqlType))
                    {
                        newSet.Add(new QualifiedSqlObject(obj.Name.Parts[0], obj.Name.Parts[1], sqlType));
                        bfsSeeds.Add(obj);
                    }
                }
            }

            // ── Step 2: Apply per-object wrapper updates (NO collection rebuild) ──────
            TSqlModelDatabase db = _server.Database;

            foreach (QualifiedSqlObject q in oldSet)
                if (!newSet.Contains(q))
                    db.GetSchema(q.SchemaName)?.RemoveObject(q.ObjectName, q.ObjectType);

            foreach (QualifiedSqlObject q in newSet)
                if (!oldSet.Contains(q))
                    db.EnsureSchema(q.SchemaName).AddObject(q.ObjectName, q.ObjectType);

            foreach (QualifiedSqlObject q in newSet)
                if (oldSet.Contains(q))
                    db.GetSchema(q.SchemaName)?.ResetObject(q.ObjectName, q.ObjectType);

            // ── Step 2b: BFS-invalidate transitive dependents of updated objects ───────
            // Walk GetReferencing() from every updated object to find all dependent views,
            // functions, and procedures (potentially chained across multiple levels) and
            // reset their lazy wrappers so cached metadata is re-fetched on next access.
            // All state is method-local; nothing is stored globally.
            if (bfsSeeds.Count > 0)
            {
                // Pre-seed visited with the changed file's own objects so we never re-reset
                // them here (they were already handled in Step 2 above).
                var visitedQualNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (QualifiedSqlObject q in newSet)
                    visitedQualNames.Add(q.SchemaName + "." + q.ObjectName);

                var bfsQueue = new Queue<TSqlObject>(bfsSeeds);
                while (bfsQueue.Count > 0)
                {
                    TSqlObject current = bfsQueue.Dequeue();
                    foreach (TSqlObject dep in current.GetReferencing(DacQueryScopes.UserDefined))
                    {
                        if (dep.Name?.Parts == null || dep.Name.Parts.Count < 2) continue;
                        string depQn = dep.Name.Parts[0] + "." + dep.Name.Parts[1];
                        if (!visitedQualNames.Add(depQn)) continue;  // already processed → skip

                        // Clear cached columns/params so the next IntelliSense request re-fetches.
                        if (TryGetSqlObjectType(dep.ObjectType, out SqlObjectType depType))
                            db.GetSchema(dep.Name.Parts[0])?.ResetObject(dep.Name.Parts[1], depType);

                        bfsQueue.Enqueue(dep);
                    }
                }
            }

            // ── Step 3: Patch _sourceLocations and _duplicates under one lock ──────────
            lock (_sourceLock)
            {
                // Clean up _sourceLocations by scanning for entries pointing to this file.
                var staleKeys = _sourceLocations
                    .Where(kv => kv.Value.SourceName != null &&
                                 string.Equals(kv.Value.SourceName, sourceName,
                                     StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (string key in staleKeys)
                    _sourceLocations.Remove(key);

                // Remove this file's previous counts from every duplicate bucket before applying
                // newCounts. This is keyed by exact qualified-name entries currently tracked in
                // _duplicates, so it cannot miss objects that weren't represented in oldSet.
                var duplicateKeysToRemove = new List<string>();
                foreach (var kv in _duplicates)
                {
                    Dictionary<string, int> fileCounts = kv.Value;
                    fileCounts.Remove(sourceName);
                    if (fileCounts.Count == 0)
                    {
                        duplicateKeysToRemove.Add(kv.Key);
                    }
                }
                foreach (string key in duplicateKeysToRemove)
                {
                    _duplicates.Remove(key);
                }

                // Apply new source locations and occurrence counts gathered in Step 1 — no second model scan.
                foreach (var kv in newSourceLocations)
                    _sourceLocations[kv.Key] = kv.Value;

                foreach (var kv in newCounts)
                {
                    if (!_duplicates.TryGetValue(kv.Key, out Dictionary<string, int>? fileCounts))
                        _duplicates[kv.Key] = fileCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    fileCounts[sourceName] = kv.Value;
                }
            }

            // ── Step 4: Update file-to-objects mapping ───────────────────────────────
            _fileToObjects[sourceName] = newSet;
        }

        /// <summary>
        /// Returns true if <paramref name="name"/> has a total definition count greater than 1 —
        /// either the same file defines it twice, or two or more files each define it at least once.
        /// Built once at project open; patched incrementally on each save.
        /// Per call cost is O(f) where f is the number of source files that define the requested object.
        /// </summary>
        public bool IsDuplicate(string name)
        {
            lock (_sourceLock)
            {
                // Direct lookup for schema-qualified names (e.g. "dbo.Foo").
                if (_duplicates.TryGetValue(name, out Dictionary<string, int>? fileCounts) && HasMultipleDefinitions(fileCounts))
                    return true;
                // Bare name (e.g. "Foo") from binder — DacFx always stores as "dbo.Foo".
                if (!name.Contains('.'))
                    return _duplicates.TryGetValue("dbo." + name, out fileCounts) && HasMultipleDefinitions(fileCounts);
                return false;
            }
        }

        private static bool HasMultipleDefinitions(Dictionary<string, int>? fileCounts)
        {
            if (fileCounts == null)
            {
                return false;
            }

            int total = 0;
            foreach (int count in fileCounts.Values)
            {
                total += count;
                if (total > 1)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Returns the distinct user-defined schema names in the model (e.g. <c>dbo</c>, <c>sales</c>),
        /// sorted case-insensitively. Used to populate the "Move to Schema" target picker.
        /// </summary>
        public IReadOnlyList<string> GetSchemaNames()
        {
            // Explicit CREATE SCHEMA objects — covers user-defined schemas like 'sales'.
            // Filter to only those with a source file so that built-in SQL Server schemas
            // (db_owner, db_accessadmin, db_datareader, sys, INFORMATION_SCHEMA, etc.) that
            // DacFx surfaces as Schema model objects but with no project source are excluded.
            IEnumerable<string> explicitSchemas = _model.GetObjects(DacQueryScopes.UserDefined, ModelSchema.Schema)
                .Where(o => o.Name?.Parts != null && o.Name.Parts.Count > 0
                            && o.GetSourceInformation()?.SourceName != null)
                .Select(o => o.Name.Parts[0]);

            // Implicit schemas derived from top-level schema-owned objects (tables, views, procs,
            // functions). This catches 'dbo' which is rarely declared with an explicit CREATE SCHEMA.
            // We intentionally filter by TryGetSqlObjectType so that internal DacFx model objects
            // (columns, constraints, indexes, etc.) don't pollute the list with names like
            // 'SqlColumn', 'SqlTableBase', 'SqlDatabaseOptions', etc.
            IEnumerable<string> implicitSchemas = _model.GetObjects(DacQueryScopes.UserDefined)
                .Where(o => o.Name?.Parts != null && o.Name.Parts.Count >= 2
                            && TryGetSqlObjectType(o.ObjectType, out _))
                .Select(o => o.Name.Parts[0]);

            return implicitSchemas
                .Concat(explicitSchemas)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Returns the <see cref="TSqlObject"/> whose schema-qualified name matches
        /// <paramref name="qualifiedName"/> (case-insensitive), or <c>null</c> if not found.
        /// </summary>
        public TSqlObject? FindObject(string qualifiedName)
        {
            if (string.IsNullOrEmpty(qualifiedName))
                return null;
            return _model.GetObjects(DacQueryScopes.UserDefined)
                .FirstOrDefault(o =>
                    o.Name?.Parts != null &&
                    string.Join(".", o.Name.Parts).Equals(qualifiedName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Returns the distinct source file paths of all objects that directly reference
        /// <paramref name="qualifiedName"/> according to the DacFx dependency graph.
        /// Returns an empty sequence when the object cannot be resolved in the model.
        /// <para>
        /// When <paramref name="qualifiedName"/> is a top-level object (table/view/procedure), the
        /// result includes references to the object itself AND references to each of its columns,
        /// because column-level references (e.g. an extended property on a column) attach to the
        /// column object, not to the parent. When <paramref name="qualifiedName"/> is a column
        /// (e.g. <c>dbo.Table.Column</c>), the column's own referencing files are returned.
        /// </para>
        /// <para>
        /// Uses <see cref="DacQueryScopes.All"/> (not <see cref="DacQueryScopes.UserDefined"/>) so
        /// that extended properties — emitted as <c>sp_addextendedproperty</c> in their own file —
        /// are included. DacFx does not classify extended properties as user-defined, so the narrower
        /// scope would drop a separate extended-property file from the rename candidate set. System
        /// objects surfaced by the wider scope have no source file and are filtered out below.
        /// </para>
        /// </summary>
        public IEnumerable<string> GetReferencingFilePaths(string qualifiedName)
        {
            if (string.IsNullOrEmpty(qualifiedName))
                return Enumerable.Empty<string>();

            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            TSqlObject? topLevel = FindObject(qualifiedName);
            if (topLevel != null)
            {
                // Table/view/proc: its own references plus every column's references.
                CollectReferencingSourceFiles(topLevel, found);
                if (topLevel.ObjectType == ModelSchema.Schema)
                {
                    // Schema: DacFx does not report the files that merely name the schema in an
                    // extended property's @level0name as "referencing" it. Include the source files
                    // of every object in the schema (and their columns' referencing files) so those
                    // inline sp_addextendedproperty calls are scanned.
                    CollectSchemaMemberFiles(qualifiedName, found);
                }
                else
                {
                    foreach (TSqlObject column in GetColumnsOf(qualifiedName))
                        CollectReferencingSourceFiles(column, found);
                }
            }
            else
            {
                // Not a top-level object — resolve it as a column. Match the fully qualified
                // name first (e.g. "dbo.Table.Column"); if the name is unqualified (e.g. just
                // "Column"), fall back to every column that shares that final name part so the
                // referencing files of the intended column are not missed.
                bool isQualified = qualifiedName.IndexOf('.') > 0;
                foreach (TSqlObject column in FindColumns(qualifiedName))
                {
                    CollectReferencingSourceFiles(column, found);

                    // A view or function that selects the column under its own name (SELECT description
                    // FROM dbo.a) has an output column of that name, which the rename changes too, so the
                    // files that use that output column change as well.
                    if (isQualified)
                    {
                        foreach (TSqlObject passedOn in GetColumnAndPassThroughs(column).Skip(1))
                            CollectReferencingSourceFiles(passedOn, found);
                    }
                }
            }

            return found;
        }

        /// <summary>
        /// Returns <paramref name="column"/> followed by the view and function output columns that
        /// pass it on under the same name, directly (CREATE VIEW v AS SELECT description FROM a) or
        /// through another such column (CREATE VIEW v2 AS SELECT description FROM v). Renaming the
        /// column renames all of them, since every identifier with the old name in those views and
        /// functions is rewritten. An output column with another name (a.description AS details) isn't
        /// included: it keeps its name.
        /// </summary>
        private static List<TSqlObject> GetColumnAndPassThroughs(TSqlObject column)
        {
            var result = new List<TSqlObject> { column };
            if (column.Name?.Parts == null || column.Name.Parts.Count == 0)
                return result;

            string columnName = column.Name.Parts[column.Name.Parts.Count - 1];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { string.Join(".", column.Name.Parts) };
            for (int i = 0; i < result.Count; i++)
            {
                foreach (TSqlObject dependent in result[i].GetReferencing(DacQueryScopes.All))
                {
                    if (dependent.ObjectType == ModelSchema.Column &&
                        dependent.Name?.Parts != null && dependent.Name.Parts.Count >= 2 &&
                        string.Equals(dependent.Name.Parts[dependent.Name.Parts.Count - 1], columnName, StringComparison.OrdinalIgnoreCase) &&
                        seen.Add(string.Join(".", dependent.Name.Parts)))
                    {
                        result.Add(dependent);
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Adds the source file of every object that directly references <paramref name="obj"/>
        /// (using <see cref="DacQueryScopes.All"/>) into <paramref name="found"/>. System objects
        /// with no source file are skipped.
        /// </summary>
        private static void CollectReferencingSourceFiles(TSqlObject obj, HashSet<string> found)
        {
            foreach (TSqlObject dep in obj.GetReferencing(DacQueryScopes.All))
            {
                string? path = dep.GetSourceInformation()?.SourceName;
                if (path != null)
                    found.Add(path);
            }
        }

        /// <summary>
        /// Adds, for every user-defined object whose schema is <paramref name="schemaName"/>, the
        /// object's own source file and the referencing files of each of its columns. This surfaces
        /// inline <c>sp_addextendedproperty</c> calls that name the schema via <c>@level0name</c> but
        /// are not reported by DacFx as referencing the schema object.
        /// </summary>
        private void CollectSchemaMemberFiles(string schemaName, HashSet<string> found)
        {
            foreach (TSqlObject obj in _model.GetObjects(DacQueryScopes.UserDefined))
            {
                if (obj.Name?.Parts == null || obj.Name.Parts.Count < 2 ||
                    !string.Equals(obj.Name.Parts[0], schemaName, StringComparison.OrdinalIgnoreCase))
                    continue;

                string? source = obj.GetSourceInformation()?.SourceName;
                if (source != null)
                    found.Add(source);

                // Include referencing files of the object itself — extended properties can target
                // the object directly (not just its columns via @level1name), so we need these too.
                CollectReferencingSourceFiles(obj, found);

                // Extended properties attach to the column object, so include each column's
                // referencing files in case they are scripted in a separate file.
                foreach (TSqlObject column in GetColumnChildren(obj))
                    CollectReferencingSourceFiles(column, found);
            }
        }

        /// <summary>
        /// Returns the column objects belonging to the table whose schema-qualified name is
        /// <paramref name="tableQualifiedName"/> (e.g. all columns of "dbo.Orders"). Columns are
        /// not top-level types in DacFx and cannot be queried via <c>GetObjects</c>; they are
        /// reached as composing children of the table via <see cref="TSqlObject.GetChildren()"/>.
        /// </summary>
        private IEnumerable<TSqlObject> GetColumnsOf(string tableQualifiedName)
        {
            TSqlObject? table = FindObject(tableQualifiedName);
            return table == null ? Enumerable.Empty<TSqlObject>() : GetColumnChildren(table);
        }

        /// <summary>
        /// Returns the child objects of <paramref name="table"/> that are columns.
        /// </summary>
        private static IEnumerable<TSqlObject> GetColumnChildren(TSqlObject table)
        {
            foreach (TSqlObject child in table.GetChildren(DacQueryScopes.All))
            {
                if (child.ObjectType == ModelSchema.Column)
                    yield return child;
            }
        }

        /// <summary>
        /// Resolves a column reference to one or more <see cref="TSqlObject"/> columns. A fully
        /// qualified name (e.g. "dbo.Table.Column") resolves to the matching column of that table;
        /// an unqualified name (e.g. "Column") resolves to every column across all user-defined
        /// objects whose final name part matches. Columns are reached via the parent's
        /// <see cref="TSqlObject.GetChildren()"/> because they are not top-level DacFx types.
        /// </summary>
        private IEnumerable<TSqlObject> FindColumns(string columnName)
        {
            int lastDot = columnName.LastIndexOf('.');
            if (lastDot > 0)
            {
                // Qualified: resolve the parent table, then match the trailing column name part.
                string parentName = columnName.Substring(0, lastDot);
                string lastPart = columnName.Substring(lastDot + 1);
                TSqlObject? table = FindObject(parentName);
                if (table == null)
                    yield break;
                foreach (TSqlObject column in GetColumnChildren(table))
                {
                    if (column.Name?.Parts != null && column.Name.Parts.Count > 0 &&
                        string.Equals(column.Name.Parts[column.Name.Parts.Count - 1], lastPart, StringComparison.OrdinalIgnoreCase))
                        yield return column;
                }
                yield break;
            }

            // Unqualified: scan every user-defined object's columns for a matching final name part.
            foreach (TSqlObject obj in _model.GetObjects(DacQueryScopes.UserDefined))
            {
                foreach (TSqlObject column in GetColumnChildren(obj))
                {
                    if (column.Name?.Parts != null && column.Name.Parts.Count > 0 &&
                        string.Equals(column.Name.Parts[column.Name.Parts.Count - 1], columnName, StringComparison.OrdinalIgnoreCase))
                        yield return column;
                }
            }
        }

        /// <summary>
        /// Returns <c>true</c> when <paramref name="qualifiedName"/> resolves to a top-level object
        /// (table/view/procedure/function) or to a column. Used to normalize names that may carry a
        /// database prefix or be column references.
        /// </summary>
        public bool CanResolveName(string qualifiedName)
        {
            if (string.IsNullOrEmpty(qualifiedName))
                return false;
            lock (_sourceLock)
            {
                if (_sourceLocations.ContainsKey(qualifiedName))
                    return true;
            }
            return FindColumns(qualifiedName).Any();
        }

        /// <summary>
        /// Whether <paramref name="qualifiedName"/> names a column (e.g. "dbo.Table.Column") rather
        /// than a top-level object.
        /// </summary>
        public bool IsColumnName(string qualifiedName) =>
            !string.IsNullOrEmpty(qualifiedName) && FindObject(qualifiedName) == null && FindColumns(qualifiedName).Any();

        /// <summary>
        /// Returns the source file that defines <paramref name="qualifiedName"/>, resolving both
        /// top-level objects and columns. A column resolves to its own source file, or, if DacFx
        /// reports none, to the parent table's file. Returns <c>null</c> when unresolved.
        /// </summary>
        public string? GetDefiningFilePath(string qualifiedName)
        {
            if (string.IsNullOrEmpty(qualifiedName))
                return null;

            lock (_sourceLock)
            {
                if (_sourceLocations.TryGetValue(qualifiedName, out SourceInformation? si) && si?.SourceName != null)
                    return si.SourceName;
            }

            // Column (qualified or unqualified): use the column's own source file, falling back to
            // the parent table's file when DacFx reports no source for the column itself.
            TSqlObject? column = FindColumns(qualifiedName).FirstOrDefault();
            string? columnSource = column?.GetSourceInformation()?.SourceName;
            if (columnSource != null)
                return columnSource;

            if (column?.Name?.Parts != null && column.Name.Parts.Count >= 2)
            {
                string parentName = string.Join(".", column.Name.Parts.Take(column.Name.Parts.Count - 1));
                lock (_sourceLock)
                {
                    if (_sourceLocations.TryGetValue(parentName, out SourceInformation? parentSi))
                        return parentSi?.SourceName;
                }
            }

            return null;
        }

        /// <summary>
        /// Resolves an unqualified name to its full schema-qualified name by finding the first
        /// user-defined object whose last name part matches <paramref name="lastPart"/>
        /// (case-insensitive). Returns the joined full name (e.g. "dbo.Customers") or
        /// <c>null</c> if no match is found.
        /// </summary>
        public string? FindQualifiedNameByLastPart(string lastPart)
        {
            if (string.IsNullOrEmpty(lastPart))
                return null;
            var obj = _model.GetObjects(DacQueryScopes.UserDefined)
                .FirstOrDefault(o =>
                    o.Name?.Parts != null && o.Name.Parts.Count > 0 &&
                    string.Equals(o.Name.Parts[o.Name.Parts.Count - 1], lastPart, StringComparison.OrdinalIgnoreCase));
            return obj?.Name?.Parts != null ? string.Join(".", obj.Name.Parts) : null;
        }

        /// <summary>
        /// Resolves an unqualified column name (e.g. "description") to the single column it denotes
        /// when read from <paramref name="filePath"/>, and returns that column's full name (e.g.
        /// "dbo.a.description").
        /// <para>
        /// Several tables can have a column with the same name, and an unqualified lookup would
        /// match all of them. The column is the only one defined in <paramref name="filePath"/>,
        /// when the file references no other (the cursor is on a <c>CREATE TABLE</c> column), or the
        /// only one referenced by an object defined in <paramref name="filePath"/>, when the file
        /// defines none (the cursor is in a query on that table). A reference to a view or function
        /// column that passes a table column on under the same name counts as a reference to the
        /// table column. This holds even when only one table has a column with that name: a file
        /// that uses none of them, such as a query on a view that only has an output column of that
        /// name (<c>SELECT 1 AS Id</c>), doesn't name that table's column.
        /// </para>
        /// </summary>
        /// <param name="columnName">The unqualified column name.</param>
        /// <param name="filePath">Path of the project file the name was read from.</param>
        /// <param name="isAmbiguous">
        /// <c>true</c> when a table has a column with this name and the file does not single out one
        /// table's column.
        /// </param>
        /// <returns>The column's full name, or <c>null</c> when no single column matches.</returns>
        public string? ResolveUnqualifiedColumnName(string columnName, string? filePath, out bool isAmbiguous)
        {
            isAmbiguous = false;
            if (string.IsNullOrEmpty(columnName) || columnName.IndexOf('.') >= 0)
                return null;

            List<TSqlObject> candidates = GetTableColumnsNamed(columnName);
            if (candidates.Count == 0)
                return null;

            List<TSqlObject> defined = candidates
                .Where(c => IsSameFile(GetColumnSourceFile(c), filePath))
                .ToList();
            List<TSqlObject> referencedElsewhere = candidates
                .Except(defined)
                .Where(c => GetColumnAndPassThroughs(c)
                    .SelectMany(column => column.GetReferencing(DacQueryScopes.All))
                    .Any(dep => IsSameFile(dep.GetSourceInformation()?.SourceName, filePath)))
                .ToList();

            // A file that defines one of the columns and also references another one (e.g. a
            // foreign key to a same-named column) doesn't say which one the cursor is on.
            List<TSqlObject> narrowed = defined.Count == 1 && referencedElsewhere.Count == 0
                ? defined
                : defined.Count == 0 && referencedElsewhere.Count == 1
                    ? referencedElsewhere
                    : new List<TSqlObject>();

            if (narrowed.Count != 1)
            {
                isAmbiguous = true;
                return null;
            }

            return string.Join(".", narrowed[0].Name.Parts);
        }

        /// <summary>
        /// Whether any of <paramref name="filePaths"/> defines or references something with the name
        /// of <paramref name="fullName"/> that isn't renamed with it. Rename rewrites every identifier
        /// with the old name in the files it changes, so in such a file it would also rename that
        /// other thing. For a column (e.g. "dbo.Customers.CustomerId") that is:
        /// <list type="bullet">
        ///   <item>another table's column, for example through a foreign key to it, with no refactorlog
        ///   entry, so publish would drop and re-create it;</item>
        ///   <item>a view, function or table type column that doesn't pass this column on
        ///   (<c>SELECT 1 AS CustomerId</c>), or, when the column being renamed is a view or function
        ///   column, the table column it passes on;</item>
        ///   <item>a table, view, schema, data type or other object with that name, for example the
        ///   table <c>dbo.Status</c> that a <c>Status</c> column's foreign key references.</item>
        /// </list>
        /// For a table or other object (e.g. "dbo.Status"), it's anything else with that name, such as
        /// the column <c>dbo.Orders.Status</c>, the table <c>sales.Status</c> or a column of
        /// <c>dbo.Status</c> itself named <c>Status</c>.
        /// Objects of referenced databases and system objects count when the model has them (a dacpac
        /// reference, or a master reference for <c>sys</c> views), and so does another database's
        /// object that a file names, such as <c>[OtherDb].dbo.b.description</c>, with the database
        /// name. Extended properties follow the rename and don't count, but the objects they
        /// describe do.
        /// </summary>
        /// <param name="fullName">Full name of the column or object being renamed.</param>
        /// <param name="filePaths">The files the rename would change.</param>
        /// <returns><c>false</c> when <paramref name="fullName"/> isn't a schema-qualified column or object.</returns>
        public bool FilesUseAnotherSameNamedObject(string fullName, IEnumerable<string> filePaths)
        {
            if (string.IsNullOrEmpty(fullName) || filePaths == null)
                return false;

            int lastDot = fullName.LastIndexOf('.');
            if (lastDot <= 0 || lastDot == fullName.Length - 1)
                return false;

            TSqlObject? column = FindColumns(fullName).FirstOrDefault();
            TSqlObject? target = column ?? FindObject(fullName);
            if (target?.Name?.Parts == null || target.Name.Parts.Count == 0)
                return false;

            IList<string> targetParts = target.Name.Parts;
            string name = targetParts[targetParts.Count - 1];
            var renamed = new HashSet<string>(
                column != null ? GetColumnAndPassThroughs(column).Select(c => string.Join(".", c.Name.Parts)) : new[] { string.Join(".", targetParts) },
                StringComparer.OrdinalIgnoreCase);

            foreach (TSqlObject used in GetObjectsUsedByFiles(filePaths))
            {
                if (used.ObjectType == ModelSchema.ExtendedProperty || used.Name?.Parts == null)
                    continue;
                if (renamed.Contains(string.Join(".", used.Name.Parts)))
                    continue;
                // A table's own columns and indexes, or a procedure's parameters, start with its name,
                // which is renamed with it. Only their own names count, such as a column of dbo.Status
                // that is itself named Status.
                IEnumerable<string> parts = column == null && IsNamedUnder(used.Name.Parts, targetParts)
                    ? used.Name.Parts.Skip(targetParts.Count)
                    : used.Name.Parts;
                if (parts.Any(part => string.Equals(part, name, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            // Another database's objects, such as [OtherDb].dbo.b.description, are never the renamed
            // object. The database name counts too: rename would rewrite it as well.
            foreach (ObjectIdentifier otherDatabaseName in GetOtherDatabaseNamesUsedByFiles(filePaths))
            {
                if (otherDatabaseName.ExternalParts.Concat(otherDatabaseName.Parts ?? (IEnumerable<string>)Array.Empty<string>())
                        .Any(part => string.Equals(part, name, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Whether <paramref name="filePath"/> defines or references a column named
        /// <paramref name="columnName"/>, of any table, view or function, in any scope, including
        /// another database's column that the file names, such as <c>[OtherDb].dbo.b.Status</c>.
        /// </summary>
        public bool FileUsesColumnNamed(string columnName, string filePath)
        {
            if (string.IsNullOrEmpty(columnName) || string.IsNullOrEmpty(filePath))
                return false;

            bool IsColumnNamed(IList<string>? parts) =>
                parts != null && parts.Count >= 2 &&
                string.Equals(parts[parts.Count - 1], columnName, StringComparison.OrdinalIgnoreCase);

            string[] files = { filePath };
            return GetObjectsUsedByFiles(files).Any(used => used.ObjectType == ModelSchema.Column && IsColumnNamed(used.Name?.Parts)) ||
                // Another database's schema.table.column; its objects aren't resolved, so only the name says so.
                GetOtherDatabaseNamesUsedByFiles(files).Any(other => other.Parts?.Count >= 3 && IsColumnNamed(other.Parts));
        }

        /// <summary>
        /// Everything the user-defined objects of <paramref name="filePaths"/> are or use: see
        /// <see cref="GetObjectAndWhatItUses"/>.
        /// </summary>
        private IEnumerable<TSqlObject> GetObjectsUsedByFiles(IEnumerable<string> filePaths) =>
            GetObjectsDefinedInFiles(filePaths).SelectMany(GetObjectAndWhatItUses);

        /// <summary>
        /// The names of the other-database objects that the user-defined objects of
        /// <paramref name="filePaths"/> and their children reference, such as
        /// <c>[OtherDb].[dbo].[b].[description]</c> (the database is in
        /// <see cref="ObjectIdentifier.ExternalParts"/>). DacFx records these references by name and
        /// doesn't resolve them to model objects, so <see cref="TSqlObject.GetReferenced(DacExternalQueryScopes)"/>
        /// doesn't return them.
        /// </summary>
        private IEnumerable<ObjectIdentifier> GetOtherDatabaseNamesUsedByFiles(IEnumerable<string> filePaths)
        {
            foreach (TSqlObject obj in GetObjectsDefinedInFiles(filePaths))
            {
                foreach (TSqlObject user in new[] { obj }.Concat(obj.GetChildren(DacQueryScopes.All)))
                {
                    foreach (ModelRelationshipInstance reference in user.GetReferencedRelationshipInstances(DacExternalQueryScopes.All))
                    {
                        ObjectIdentifier? referenced = reference.ObjectName;
                        if (referenced?.ExternalParts != null && referenced.ExternalParts.Count > 0)
                            yield return referenced;
                    }
                }
            }
        }

        /// <summary>The user-defined objects whose source is one of <paramref name="filePaths"/>.</summary>
        private IEnumerable<TSqlObject> GetObjectsDefinedInFiles(IEnumerable<string> filePaths)
        {
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in filePaths)
            {
                string? fullPath = GetFullPathOrNull(path);
                if (fullPath != null)
                    files.Add(fullPath);
            }

            foreach (TSqlObject obj in _model.GetObjects(DacQueryScopes.UserDefined))
            {
                string? source = GetFullPathOrNull(obj.GetSourceInformation()?.SourceName);
                if (source != null && files.Contains(source))
                    yield return obj;
            }
        }

        private static bool IsNamedUnder(IList<string> parts, IList<string> parentParts)
        {
            if (parts.Count <= parentParts.Count)
                return false;
            for (int i = 0; i < parentParts.Count; i++)
            {
                if (!string.Equals(parts[i], parentParts[i], StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// <paramref name="obj"/>, its children (such as a table's columns), and everything they
        /// reference in any scope: tables, columns, schemas, data types, and objects of referenced
        /// databases. Another database's objects aren't resolved, so they aren't among them: see
        /// <see cref="GetOtherDatabaseNamesUsedByFiles"/>.
        /// </summary>
        private static IEnumerable<TSqlObject> GetObjectAndWhatItUses(TSqlObject obj)
        {
            yield return obj;
            foreach (TSqlObject referenced in obj.GetReferenced(DacQueryScopes.All))
                yield return referenced;
            foreach (TSqlObject child in obj.GetChildren(DacQueryScopes.All))
            {
                yield return child;
                foreach (TSqlObject referenced in child.GetReferenced(DacQueryScopes.All))
                    yield return referenced;
            }
        }

        private static string? GetFullPathOrNull(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return null;
            try
            {
                return System.IO.Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return path;
            }
        }

        /// <summary>
        /// Table columns named <paramref name="columnName"/>, in every table. Only table columns: a
        /// view or function that selects the column exposes a column of the same name, and that
        /// file would otherwise "define" it.
        /// </summary>
        private List<TSqlObject> GetTableColumnsNamed(string columnName)
        {
            return _model.GetObjects(DacQueryScopes.UserDefined, ModelSchema.Table)
                .SelectMany(GetColumnChildren)
                .Where(c => c.Name?.Parts != null && c.Name.Parts.Count >= 2 &&
                    string.Equals(c.Name.Parts[c.Name.Parts.Count - 1], columnName, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        /// <summary>
        /// Returns the source file of <paramref name="column"/>, or of its parent object when DacFx
        /// reports no source for the column itself.
        /// </summary>
        private string? GetColumnSourceFile(TSqlObject column)
        {
            string? source = column.GetSourceInformation()?.SourceName;
            if (source != null)
                return source;

            string parentName = string.Join(".", column.Name.Parts.Take(column.Name.Parts.Count - 1));
            lock (_sourceLock)
            {
                return _sourceLocations.TryGetValue(parentName, out SourceInformation? parentSi)
                    ? parentSi?.SourceName
                    : null;
            }
        }

        private static bool IsSameFile(string? path1, string? path2)
        {
            if (string.IsNullOrEmpty(path1) || string.IsNullOrEmpty(path2))
                return false;
            try
            {
                return string.Equals(
                    System.IO.Path.GetFullPath(path1),
                    System.IO.Path.GetFullPath(path2),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return string.Equals(path1, path2, StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// Tries to retrieve the four strings needed to write a DacFx <c>.refactorlog</c> entry
        /// for a rename operation.<br/>
        /// Handles two cases:
        /// <list type="bullet">
        ///   <item>Schema-level objects (table, view, procedure, function) — looked up via <paramref name="qualifiedName"/>.</item>
        ///   <item>Columns — when <paramref name="qualifiedName"/> is not found as a top-level object,
        ///         scans every table for a column whose last name part matches <paramref name="lastNamePart"/>.</item>
        /// </list>
        /// </summary>
        /// <param name="qualifiedName">Schema-qualified name computed during the rename (e.g. "dbo.Customers").</param>
        /// <param name="lastNamePart">The bare token text at the cursor (e.g. "Customers" or "Id").</param>
        /// <param name="elementName">Bracket-quoted full element name: <c>[dbo].[Customers]</c> or <c>[dbo].[T1].[C1]</c>.</param>
        /// <param name="elementType">Refactorlog element type string: e.g. <c>SqlTable</c>, <c>SqlSimpleColumn</c>.</param>
        /// <param name="parentElementName">Bracket-quoted parent name: <c>[dbo]</c> or <c>[dbo].[T1]</c>.</param>
        /// <param name="parentElementType">Refactorlog parent type string: <c>SqlSchema</c> or <c>SqlTable</c>.</param>
        /// <returns>True when all four values are populated; false when the symbol cannot be mapped.</returns>
        public bool TryGetRefactorInfo(
            string qualifiedName,
            string lastNamePart,
            out string? elementName,
            out string? elementType,
            out string? parentElementName,
            out string? parentElementType)
        {
            elementName = elementType = parentElementName = parentElementType = null;

            // ── Case 1: schema-level object ────────────────────────────────────────
            TSqlObject? obj = FindObject(qualifiedName);

            if (obj != null)
            {
                string? refactorType = SchemaLevelRefactorType(obj.ObjectType);
                if (refactorType == null) return false;

                elementName       = BracketParts(obj.Name.Parts);
                elementType       = refactorType;
                // Parent is the schema (all parts except last).
                parentElementName = BracketParts(obj.Name.Parts, skipLast: 1);
                parentElementType = "SqlSchema";
                return true;
            }

            // ── Case 2: column — resolve via FindColumns, preferring the qualified name ─
            // Match on the resolved qualifiedName first (e.g. "dbo.Customers.CustomerName") so the
            // correct column is selected even when its short name is shared across tables (e.g. "Id");
            // only fall back to the bare lastNamePart when the qualified lookup finds nothing.
            TSqlObject? col = null;
            if (!string.IsNullOrEmpty(qualifiedName))
                col = FindColumns(qualifiedName).FirstOrDefault();
            if (col == null && !string.IsNullOrEmpty(lastNamePart))
                col = FindColumns(lastNamePart).FirstOrDefault();

            if (col?.Name?.Parts != null && col.Name.Parts.Count >= 2)
            {
                elementName       = BracketParts(col.Name.Parts);
                elementType       = "SqlSimpleColumn";
                // Parent is the owning table (all parts except the column name).
                parentElementName = BracketParts(col.Name.Parts, skipLast: 1);
                parentElementType = "SqlTable";
                return true;
            }

            return false;
        }

        /// <summary>Converts a list of name parts into a bracket-quoted string, e.g. ["dbo","T1"] → "[dbo].[T1]".</summary>
        /// <param name="parts">Name parts from <see cref="TSqlObject.Name"/>.</param>
        /// <param name="skipLast">How many trailing parts to omit (0 = include all).</param>
        private static string BracketParts(IList<string> parts, int skipLast = 0)
        {
            int take = parts.Count - skipLast;
            if (take <= 0) return string.Empty;
            // SQL bracket quoting requires a literal "]" inside an identifier to be escaped as "]]".
            return string.Join(".", parts.Take(take).Select(p => $"[{p.Replace("]", "]]")}]"));
        }

        /// <summary>Maps a DacFx <see cref="ModelTypeClass"/> to the refactorlog element type string for schema-level objects.</summary>
        private static string? SchemaLevelRefactorType(ModelTypeClass modelType)
        {
            if (modelType == ModelSchema.Table)               return "SqlTable";
            if (modelType == ModelSchema.View)                return "SqlView";
            if (modelType == ModelSchema.Procedure)           return "SqlProcedure";
            if (modelType == ModelSchema.ScalarFunction)      return "SqlScalarFunction";
            if (modelType == ModelSchema.TableValuedFunction) return "SqlTableValuedFunction";
            if (modelType == ModelSchema.DataType)            return "SqlUserDefinedDataType";
            if (modelType == ModelSchema.TableType)           return "SqlTableType";
            if (modelType == ModelSchema.Sequence)            return "SqlSequence";
            if (modelType == ModelSchema.DmlTrigger)          return "SqlDmlTrigger";
            return null;
        }

        private static bool TryGetSqlObjectType(ModelTypeClass modelType, out SqlObjectType sqlType)
        {
            if (modelType == ModelSchema.Table)               { sqlType = SqlObjectType.Table;                return true; }
            if (modelType == ModelSchema.View)                { sqlType = SqlObjectType.View;                 return true; }
            if (modelType == ModelSchema.Procedure)           { sqlType = SqlObjectType.StoredProcedure;      return true; }
            if (modelType == ModelSchema.ScalarFunction)      { sqlType = SqlObjectType.ScalarFunction;       return true; }
            if (modelType == ModelSchema.TableValuedFunction) { sqlType = SqlObjectType.TableValuedFunction;  return true; }
            if (modelType == ModelSchema.DataType)            { sqlType = SqlObjectType.UserDefinedDataType;  return true; }
            if (modelType == ModelSchema.TableType)           { sqlType = SqlObjectType.UserDefinedTableType; return true; }
            sqlType = default;
            return false;
        }

        /// <summary>
        /// Picks up a change to the model's database references: objects from same-database and master
        /// references appear in the project database, and each <paramref name="referencedDatabases"/> entry
        /// becomes a database for three-part names. The binder must be recreated afterwards, as after any
        /// other metadata change.
        /// </summary>
        /// <remarks>
        /// Call while holding the lock that serializes changes to the project's model.
        /// </remarks>
        public void RefreshReferences(IEnumerable<ProjectReferencedDatabase> referencedDatabases)
        {
            if (referencedDatabases == null)
                throw new ArgumentNullException(nameof(referencedDatabases));

            _server.Database.ResetSchemaMap();
            _server.SetReferencedDatabases(referencedDatabases);
        }

        /// <inheritdoc/>
        public override IServer Server => _server;

        /// <inheritdoc/>
        public override MetadataProviderEventHandler? AfterBindHandler => null;

        /// <inheritdoc/>
        public override MetadataProviderEventHandler? BeforeBindHandler => null;
    }
}
