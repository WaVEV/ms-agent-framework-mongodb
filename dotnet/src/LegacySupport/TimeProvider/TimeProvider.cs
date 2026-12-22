// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* The subset of System.TimeProvider (.NET 8) this library uses, for older frameworks. */

namespace System;

/// <summary>Provides an abstraction for time.</summary>
[Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
internal abstract class TimeProvider
{
    /// <summary>Gets a <see cref="TimeProvider"/> that provides a clock based on <see cref="DateTimeOffset.UtcNow"/>.</summary>
    public static TimeProvider System { get; } = new SystemTimeProvider();

    /// <summary>Gets a <see cref="DateTimeOffset"/> value whose date and time are set to the current Coordinated
    /// Universal Time (UTC) date and time and whose offset is <see cref="TimeSpan.Zero"/>.</summary>
    /// <returns>The current UTC date and time.</returns>
    public virtual DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow;

    private sealed class SystemTimeProvider : TimeProvider
    {
    }
}
