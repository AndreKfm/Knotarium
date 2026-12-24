// Copyright 2026 Andre Kaufmann
// SPDX-License-Identifier: Apache-2.0

using System;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Knotarium.Infrastructure.Persistence;

/// <summary>
/// Stores a <see cref="DateTimeOffset"/> as a sortable integer, always normalized to UTC.
/// </summary>
/// <remarks>
/// EF Core's <see cref="DateTimeOffsetToBinaryConverter"/> puts the value's <em>local</em> clock ticks in the
/// high bits and its offset in the low ones, so stored values only sort and compare as instants when they all
/// share one offset. A single value with another offset (e.g. a cron occurrence in Europe/Berlin) is compared
/// hours off by the database. Normalizing on write makes that impossible. The on-disk format is unchanged, so
/// existing rows still read back as the same instant.
/// </remarks>
public sealed class UtcDateTimeOffsetToBinaryConverter : ValueConverter<DateTimeOffset, long>
{
    private static readonly DateTimeOffsetToBinaryConverter Binary = new();

    /// <summary>Initializes a new instance of the <see cref="UtcDateTimeOffsetToBinaryConverter"/> class.</summary>
    public UtcDateTimeOffsetToBinaryConverter()
        : base(value => ToBinary(value), stored => FromBinary(stored))
    {
    }

    /// <summary>Converts a value to its stored form.</summary>
    /// <param name="value">The value, with any offset.</param>
    /// <returns>The stored integer for the same instant in UTC.</returns>
    public static long ToBinary(DateTimeOffset value) => Binary.ConvertToProviderTyped(value.ToUniversalTime());

    private static DateTimeOffset FromBinary(long stored) => Binary.ConvertFromProviderTyped(stored);
}
