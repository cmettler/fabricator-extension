// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Apache.Arrow;
using EngineeredWood.Expressions;
using EngineeredWood.Iceberg;
using Fabricator.Bridge;
using Microsoft.Extensions.Logging;
using IceSchema = EngineeredWood.Iceberg.Schema;

namespace Fabricator.Iceberg;

/// <summary>
/// ALTER TABLE on an Iceberg table through engineered-wood: <see cref="SchemaUpdate"/> for the columns and their
/// defaults, <see cref="PartitionSpecUpdate"/> for SET PARTITIONED BY, <see cref="PropertiesUpdate"/> for SET / RESET
/// of table properties (and <c>format_version</c>, an upgrade). Each statement is one metadata commit, retried on a
/// lost race by <see cref="CatalogCommitExtensions.CommitWithRetryAsync"/>; no data file is rewritten.
/// </summary>
/// <remarks>
/// <para>Defaults follow Iceberg Java, as engineered-wood does: ADD COLUMN ... DEFAULT sets both the initial-default
/// (the rows written before) and the write-default, and needs format version 3; SET / DROP DEFAULT changes only the
/// write-default. Refused, with engineered-wood's or Iceberg Java's reason: SET NOT NULL (an optional column cannot
/// become required), a change of a field inside a struct (SchemaUpdate names top-level columns), a type change that is
/// not a promotion (int to long, float to double, a wider decimal precision).</para>
/// <para>SET PARTITIONED BY replaces the spec: fields not listed are removed, listed ones not there are added (named as
/// Iceberg Java names them), fields that stay keep their place. Data files keep the spec they were written with.</para>
/// </remarks>
internal static class IcebergAlter
{
    private static readonly ILogger Log = FabricatorLog.CreateLogger("Fabricator.Iceberg");

    public static void Apply(ICatalog catalog, TableIdentifier id, AlterTableSpec spec, Field? column)
    {
        switch (spec.Kind)
        {
            case AlterTableKind.RenameTable:
                catalog.RenameTableAsync(id, new TableIdentifier(id.Namespace, spec.RequireNewName())).GetAwaiter().GetResult();
                return;
            case AlterTableKind.AddColumn:
            case AlterTableKind.DropColumn:
            case AlterTableKind.RenameColumn:
            case AlterTableKind.ColumnType:
            case AlterTableKind.DropNotNull:
            case AlterTableKind.SetDefault:
            case AlterTableKind.DropDefault:
                if (!NothingToDo(catalog, id, spec, column))
                {
                    Commit(catalog, id, spec, m => Columns(m, spec, column));
                }
                return;
            case AlterTableKind.SetPartitionedBy:
                Commit(catalog, id, spec, m => Repartition(m, spec.RequireColumns()));
                return;
            case AlterTableKind.SetTableOptions:
                Commit(catalog, id, spec, m => SetOptions(m, spec.RequireOptions()));
                return;
            case AlterTableKind.ResetTableOptions:
                Commit(catalog, id, spec, m => ResetOptions(m, spec.RequireResetOptions()));
                return;
            case AlterTableKind.SetNotNull:
                throw new NotSupportedException(
                    "ewiceberg: SET NOT NULL is not supported: Iceberg Java refuses to make an optional column required " +
                    "(rows written before may hold NULL)");
            case AlterTableKind.AddField:
            case AlterTableKind.DropField:
            case AlterTableKind.RenameField:
                throw new NotSupportedException(
                    "ewiceberg: a field inside a struct cannot be altered: engineered-wood's schema update names " +
                    "top-level columns only");
            default:
                throw new NotSupportedException(
                    $"ewiceberg: ALTER TABLE ({AlterTableSpec.WireName(spec.Kind)}) is not supported");
        }
    }

    // ADD COLUMN IF NOT EXISTS of a column there is, DROP COLUMN IF EXISTS of one there is not.
    private static bool NothingToDo(ICatalog catalog, TableIdentifier id, AlterTableSpec spec, Field? column)
    {
        if (!spec.Guard || spec.Kind is not (AlterTableKind.AddColumn or AlterTableKind.DropColumn))
        {
            return false;
        }
        var schema = Current(catalog.LoadTableAsync(id).GetAwaiter().GetResult().Metadata);
        string name = spec.Kind == AlterTableKind.AddColumn ? spec.Column ?? column?.Name ?? string.Empty : spec.RequireColumn();
        bool exists = schema.Fields.Any(f => string.Equals(f.Name, name, StringComparison.Ordinal));
        return spec.Kind == AlterTableKind.AddColumn ? exists : !exists;
    }

    // Computed once on the current metadata (nothing to commit when nothing changes), then committed with retries:
    // a lost race applies the change again to the newer metadata.
    private static void Commit(ICatalog catalog, TableIdentifier id, AlterTableSpec spec, Func<TableMetadata, TableMetadata> update)
    {
        var current = catalog.LoadTableAsync(id).GetAwaiter().GetResult().Metadata;
        if (ReferenceEquals(update(current), current))
        {
            return;
        }
        var table = catalog.CommitWithRetryAsync(id, (m, _) => new ValueTask<TableMetadata>(update(m))).GetAwaiter().GetResult();
        Log.LogDebug("iceberg {Table}: ALTER TABLE {Kind} -> schema {Schema}, spec {Spec}, format version {Version}", id,
                     AlterTableSpec.WireName(spec.Kind), table.Metadata.CurrentSchemaId, table.Metadata.DefaultSpecId,
                     table.Metadata.FormatVersion);
    }

    private static IceSchema Current(TableMetadata m) => m.Schemas.First(s => s.SchemaId == m.CurrentSchemaId);

    private static TableMetadata Columns(TableMetadata m, AlterTableSpec spec, Field? column)
    {
        var current = Current(m);
        var update = new SchemaUpdate(m);
        switch (spec.Kind)
        {
            case AlterTableKind.AddColumn:
            {
                var field = column ?? throw new InvalidOperationException("ewiceberg: ADD COLUMN without a column definition");
                string name = spec.Column ?? field.Name;
                var type = IcebergWrite.TypeOf(field);
                LiteralValue? value = spec.HasDefault && spec.DefaultLiteral is { } text
                    ? (LiteralValue?)IcebergDefaults.Literal(type, text, name)
                    : null;
                if (value is not null && m.FormatVersion < 3)
                {
                    // engineered-wood refuses it too (Iceberg Java's message); this one says what to do instead
                    throw new NotSupportedException(
                        $"ewiceberg: ADD COLUMN ... DEFAULT gives the rows written before the column its value (an " +
                        $"initial-default), which needs format version 3, and the table is v{m.FormatVersion}: " +
                        "ALTER TABLE ... SET (format_version = '3') first, or add the column and then SET DEFAULT, " +
                        "which gives new rows the value");
                }
                if (field.IsNullable)
                {
                    update.AddColumn(name, type, null, value);
                }
                else
                {
                    update.AddRequiredColumn(name, type, null, value);
                }
                break;
            }
            case AlterTableKind.DropColumn:
                update.DropColumn(spec.RequireColumn());
                break;
            case AlterTableKind.RenameColumn:
                update.RenameColumn(spec.RequireColumn(), spec.RequireNewName());
                break;
            case AlterTableKind.ColumnType:
            {
                var field = column ?? throw new InvalidOperationException("ewiceberg: a type change without the new type");
                update.UpdateColumnType(spec.RequireColumn(), IcebergWrite.TypeOf(field));
                break;
            }
            case AlterTableKind.DropNotNull:
                update.MakeOptional(spec.RequireColumn());
                break;
            case AlterTableKind.SetDefault:
            {
                string name = spec.RequireColumn();
                var type = current.Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal))?.Type
                           ?? throw new ArgumentException($"ewiceberg: the table has no column '{name}'");
                update.UpdateColumnDefault(name, spec.DefaultLiteral is { } text ? (LiteralValue?)IcebergDefaults.Literal(type, text, name) : null);
                break;
            }
            case AlterTableKind.DropDefault:
                update.UpdateColumnDefault(spec.RequireColumn(), null);
                break;
        }
        return update.Apply();
    }

    private static TableMetadata Repartition(TableMetadata m, IReadOnlyList<string> terms)
    {
        var desired = terms.Select(IcebergWrite.ParseTerm).ToList();
        var schema = Current(m);
        var spec = m.PartitionSpecs.First(s => s.SpecId == m.DefaultSpecId);
        string Source(PartitionField f) => schema.Fields.FirstOrDefault(c => c.Id == f.SourceId)?.Name ?? string.Empty;
        bool Same(PartitionField f, (Transform Transform, string Column) d) =>
            string.Equals(Source(f), d.Column, StringComparison.Ordinal) && f.Transform.Equals(d.Transform);

        var update = new PartitionSpecUpdate(m);
        bool changed = false;
        foreach (var field in spec.Fields.Where(f => f.Transform is not VoidTransform))
        {
            if (!desired.Any(d => Same(field, d)))
            {
                update.RemoveField(field.Name);
                changed = true;
            }
        }
        foreach (var d in desired)
        {
            if (!spec.Fields.Any(f => Same(f, d)))
            {
                update.AddField(d.Column, d.Transform);
                changed = true;
            }
        }
        return changed ? update.Apply() : m;
    }

    // SET (key = value, ...): format_version (an upgrade), identifier_fields (the table's row identity), and Iceberg
    // table properties as they are spelled (with a dot). Anything else is refused, as a CREATE refuses it.
    private static TableMetadata SetOptions(TableMetadata m, IReadOnlyDictionary<string, string> options)
    {
        var properties = new PropertiesUpdate(m);
        string[]? identifierFields = null;
        bool changed = false;
        foreach (var (key, value) in options)
        {
            if (key.Equals("format_version", StringComparison.OrdinalIgnoreCase))
            {
                properties.Set(TableMetadata.FormatVersionProperty, value);
            }
            else if (key.Equals("identifier_fields", StringComparison.OrdinalIgnoreCase))
            {
                identifierFields = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                continue;
            }
            else if (key.Contains('.'))
            {
                properties.Set(key, value);
            }
            else
            {
                throw new ArgumentException(
                    $"ewiceberg: unknown table option '{key}' (format_version, identifier_fields, or an Iceberg table " +
                    "property with a dot, such as write.delete.mode)");
            }
            changed = true;
        }
        var result = changed ? properties.Apply() : m;
        return identifierFields is null ? result : new SchemaUpdate(result).SetIdentifierFields(identifierFields).Apply();
    }

    private static TableMetadata ResetOptions(TableMetadata m, IReadOnlyList<string> keys)
    {
        var properties = new PropertiesUpdate(m);
        foreach (var key in keys)
        {
            if (!key.Contains('.'))
            {
                throw new ArgumentException(
                    $"ewiceberg: '{key}' cannot be reset (a format version stays; RESET takes Iceberg table properties, " +
                    "which have a dot)");
            }
            properties.Remove(key);
        }
        return properties.Apply();
    }
}
