//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.SqlTools.LanguageService.Formatter
{
    /// <summary>
    /// The formatter factory for each kind of syntax node that has its own formatting rules.
    /// </summary>
    internal static class ASTNodeFormatterFactories
    {
        private static readonly Dictionary<Type, ASTNodeFormatterFactory> factories = new ASTNodeFormatterFactory[]
        {
            new SqlBatchFormatterFactory(),
            new SqlBinaryBooleanExpressionFormatterFactory(),
            new SqlBinaryQueryExpressionFormatterFactory(),
            new SqlColumnDefinitionFormatterFactory(),
            new SqlCommonTableExpressionFormatterFactory(),
            new SqlCompoundStatementFormatterFactory(),
            new SqlCreateProcedureStatementFormatterFactory(),
            new SqlCreateTableStatementFormatterFactory(),
            new SqlDataTypeFormatterFactory(),
            new SqlFromClauseFormatterFactory(),
            new SqlInsertSpecificationFormatterFactory(),
            new SqlInsertStatementFormatterFactory(),
            new SqlProcedureDefinitionFormatterFactory(),
            new SqlQualifiedJoinTableExpressionFormatterFactory(),
            new SqlQuerySpecificationFormatterFactory(),
            new SqlQueryWithClauseFormatterFactory(),
            new SqlRowConstructorExpressionFormatterFactory(),
            new SqlSelectClauseFormatterFactory(),
            new SqlSelectSpecificationFormatterFactory(),
            new SqlSelectStatementFormatterFactory(),
            new SqlTableConstructorExpressionFormatterFactory(),
            new SqlTableDefinitionFormatterFactory(),
            new SqlViewDefinitionFormatterFactory(),
        }.ToDictionary(factory => factory.SupportedNodeType);

        /// <summary>
        /// Finds the factory for a node type.
        /// </summary>
        /// <returns>Null if there are no formatting rules for this type</returns>
        internal static ASTNodeFormatterFactory? FindFactory(Type nodeType) =>
            factories.TryGetValue(nodeType, out ASTNodeFormatterFactory? factory) ? factory : null;
    }
}
