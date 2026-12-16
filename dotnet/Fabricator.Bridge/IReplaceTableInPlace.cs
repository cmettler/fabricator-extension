// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Collections.Generic;
using Apache.Arrow;

namespace Fabricator.Bridge;

/// <summary>
/// A catalog that answers <c>CREATE OR REPLACE TABLE t (columns)</c> itself instead of being handed a
/// drop followed by a create (ABI v104, <c>create_table</c>'s <c>on_conflict = 2</c>).
/// </summary>
/// <remarks>
/// <para>Until v104 the host dropped the table and then created it, for every provider. For SQL Server that is
/// right (the two statements share the transaction's connection, so a ROLLBACK undoes both). For Delta it was
/// wrong three ways: the replace started a NEW log at version 0 (history, time travel and the change data feed
/// gone, unlike the CTAS form, which has always continued the log); inside a transaction the ROLLBACK then
/// dropped that new table as one the transaction had created, leaving no table at all; and a read before the
/// replace pinned a version the new log did not have.</para>
/// <para>Internal on purpose: only the built-in Delta provider implements it. A provider that does not is given
/// <c>DropTable(ifExists: true)</c> + <c>CreateTable</c> by the bridge, exactly what the host used to do.</para>
/// </remarks>
internal interface IReplaceTableInPlace
{
    void ReplaceTable(IReadOnlyList<string> schemaPath, string tableName, Schema columns, string? primaryKey,
                      string? uniques, string? defaults, IReadOnlyList<string>? partitionColumns,
                      IReadOnlyList<string>? sortColumns, IReadOnlyList<string>? identityColumns,
                      string? optionsJson);
}
