// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Globalization;

namespace Fabricator.Bridge;

/// <summary>
/// Reads the value of a DuckDB <c>AT (TIMESTAMP =&gt; …)</c> clause as a UTC instant.
/// </summary>
/// <remarks>
/// <para>DuckDB binds the AT expression to a constant WITHOUT a cast, and the host hands its
/// <c>Value::ToString()</c> across: a <c>TIMESTAMPTZ</c> arrives with its offset (<c>2020-06-01 11:30:00+00</c>), a
/// plain <c>TIMESTAMP</c> or a string literal arrives as written (<c>2020-06-01 11:30:00</c>).</para>
/// <para>⚠ <c>DateTime.Parse</c> with no styles converts a value that carries an offset to the MACHINE'S LOCAL
/// time. The SQL Server provider used it, so on a client east or west of UTC every <c>AT (TIMESTAMP =&gt;
/// &lt;TIMESTAMPTZ&gt;)</c> read a different instant (measured 2026-12-12: one hour later on a UTC+1 client),
/// while system versioning and Fabric's <c>FOR TIMESTAMP AS OF</c> are both UTC. A UTC machine (CI, Fabric) never
/// showed it.</para>
/// <para>A value with an offset is that instant; a value without one is taken as UTC, which is what SQL Server's
/// period columns hold and what <c>delta.snapshots()</c> reports as a commit's naive <c>timestamp</c>. The Delta
/// providers read an offset-free value as LOCAL time until 2026-12-12, so feeding a commit time from
/// <c>delta.snapshots()</c> back into <c>AT (TIMESTAMP =&gt; …)</c> missed by the client's offset (measured on a UTC+1
/// client: <i>No commit found at or before the specified timestamp</i>).</para>
/// </remarks>
public static class AtTimestamp
{
    /// <summary>The instant of <paramref name="value"/> as a UTC <see cref="DateTime"/> (Kind = Utc).</summary>
    public static DateTime ToUtc(string value) => ToInstant(value).UtcDateTime;

    /// <summary>The instant of <paramref name="value"/>; a value without an offset is taken as UTC.</summary>
    public static DateTimeOffset ToInstant(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
