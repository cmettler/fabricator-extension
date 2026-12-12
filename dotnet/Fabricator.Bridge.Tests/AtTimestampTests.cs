// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using Fabricator.Bridge;

namespace Fabricator.Bridge.Tests;

/// <summary>
/// The AT (TIMESTAMP =&gt; …) value as a UTC instant. The results must not depend on the machine's time zone: the
/// defect this pins read a TIMESTAMPTZ as local time, which only a non-UTC client ever saw.
/// </summary>
public class AtTimestampTests
{
    [Theory]
    // DuckDB's rendering of a TIMESTAMPTZ (Value::ToString): the instant in UTC with "+00".
    [InlineData("2020-06-01 11:30:00+00", 2020, 6, 1, 11, 30, 0)]
    // An offset other than zero is that instant, moved to UTC.
    [InlineData("2020-06-01 13:30:00+02", 2020, 6, 1, 11, 30, 0)]
    [InlineData("2020-06-01 06:30:00-05", 2020, 6, 1, 11, 30, 0)]
    [InlineData("2020-06-01 11:30:00+05:30", 2020, 6, 1, 6, 0, 0)]
    // No offset (a plain TIMESTAMP, or a string literal): taken as UTC, unchanged.
    [InlineData("2020-06-01 11:30:00", 2020, 6, 1, 11, 30, 0)]
    [InlineData("2024-05-02 20:44:13.700", 2024, 5, 2, 20, 44, 13)]
    public void ReadsTheInstantInUtc(string value, int y, int mo, int d, int h, int mi, int s)
    {
        var at = AtTimestamp.ToUtc(value);
        Assert.Equal(DateTimeKind.Utc, at.Kind);
        Assert.Equal(new DateTime(y, mo, d, h, mi, s, DateTimeKind.Utc), new DateTime(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc));
    }

    [Fact]
    public void KeepsMicroseconds()
    {
        var at = AtTimestamp.ToUtc("2020-06-01 11:30:00.123456+00");
        Assert.Equal(new DateTime(2020, 6, 1, 11, 30, 0, DateTimeKind.Utc).AddTicks(1_234_560), at);
    }

    [Theory]
    // The Delta providers take a DateTimeOffset. An offset-free value (delta.snapshots() reports commit times that
    // way) is UTC; a plain DateTimeOffset.Parse assumed the LOCAL offset.
    [InlineData("2026-12-12 16:25:22.991", 0)]
    [InlineData("2026-12-12 16:25:22.991+00", 0)]
    [InlineData("2026-12-12 17:25:22.991+01", 60)]
    public void ReadsAnInstantWithItsOffset(string value, int offsetMinutes)
    {
        var at = AtTimestamp.ToInstant(value);
        Assert.Equal(TimeSpan.FromMinutes(offsetMinutes), at.Offset);
        Assert.Equal(new DateTime(2026, 12, 12, 16, 25, 22, 991, DateTimeKind.Utc), at.UtcDateTime);
    }

    [Fact]
    public void DoesNotDependOnTheLocalZone()
    {
        // The old parse (DateTime.Parse without styles) returned the LOCAL wall time with Kind Local; on a UTC
        // machine its value happened to be right. The contract is the UTC wall time, whatever the local zone.
        var at = AtTimestamp.ToUtc("2020-06-01 11:30:00+00");
        Assert.Equal(new DateTime(2020, 6, 1, 11, 30, 0, DateTimeKind.Utc), at);
        Assert.Equal(DateTimeKind.Utc, at.Kind);
    }
}
