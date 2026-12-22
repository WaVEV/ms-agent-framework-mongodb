// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* Small .NET Core / .NET 5+ BCL members this library uses, for older frameworks. Each matches the behaviour of the
   member it stands in for. */

using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace System;

[ExcludeFromCodeCoverage]
internal static class CorePolyfills
{
    extension(Convert)
    {
        /// <summary>Converts an array of 8-bit unsigned integers to its equivalent string representation that is
        /// encoded with uppercase hex characters.</summary>
        /// <param name="inArray">An array of 8-bit unsigned integers.</param>
        /// <returns>The string representation in hex of the elements in <paramref name="inArray"/>.</returns>
        public static string ToHexString(byte[] inArray)
        {
            ArgumentNullException.ThrowIfNull(inArray);
            return BitConverter.ToString(inArray).Replace("-", string.Empty);
        }
    }

    extension(float)
    {
        /// <summary>Determines whether the specified value is finite (zero, subnormal, or normal).</summary>
        /// <param name="f">The value to check.</param>
        /// <returns><see langword="true"/> if the value is finite; otherwise, <see langword="false"/>.</returns>
        public static bool IsFinite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);
    }

    extension(double)
    {
        /// <summary>Determines whether the specified value is finite (zero, subnormal, or normal).</summary>
        /// <param name="d">The value to check.</param>
        /// <returns><see langword="true"/> if the value is finite; otherwise, <see langword="false"/>.</returns>
        public static bool IsFinite(double d) => !double.IsNaN(d) && !double.IsInfinity(d);
    }

    extension(Enum)
    {
        /// <summary>Retrieves an array of the values of the constants in a specified enumeration type.</summary>
        /// <typeparam name="TEnum">The type of the enumeration.</typeparam>
        /// <returns>An array that contains the values of the constants in <typeparamref name="TEnum"/>.</returns>
        public static TEnum[] GetValues<TEnum>()
            where TEnum : struct, Enum => (TEnum[])Enum.GetValues(typeof(TEnum));
    }

    extension(string)
    {
        /// <summary>Concatenates the members of a collection, using the specified separator between each member.</summary>
        /// <param name="separator">The character to use as a separator.</param>
        /// <param name="values">A collection that contains the strings to concatenate.</param>
        /// <returns>A string that consists of the members of <paramref name="values"/> delimited by
        /// <paramref name="separator"/>.</returns>
        public static string Join(char separator, IEnumerable<string?> values) =>
            string.Join(separator.ToString(), values);

        /// <summary>Creates a new string by using the specified provider to control the formatting of the specified
        /// interpolated string.</summary>
        /// <param name="provider">An object that supplies culture-specific formatting information.</param>
        /// <param name="formattable">The interpolated string.</param>
        /// <returns>The string that results from formatting the interpolated string using the specified format
        /// provider.</returns>
        public static string Create(IFormatProvider? provider, FormattableString formattable)
        {
            ArgumentNullException.ThrowIfNull(formattable);
            return formattable.ToString(provider);
        }
    }

    extension(string value)
    {
        /// <summary>Determines whether this string instance starts with the specified character.</summary>
        /// <param name="c">The character to compare.</param>
        /// <returns><see langword="true"/> if <paramref name="c"/> matches the beginning of this string; otherwise,
        /// <see langword="false"/>.</returns>
        public bool StartsWith(char c) => value.Length != 0 && value[0] == c;
    }

    extension(Stopwatch)
    {
        /// <summary>Gets the elapsed time since the <paramref name="startingTimestamp"/> value retrieved using
        /// <see cref="Stopwatch.GetTimestamp"/>.</summary>
        /// <param name="startingTimestamp">The timestamp marking the beginning of the time period.</param>
        /// <returns>A <see cref="TimeSpan"/> for the elapsed time between the starting timestamp and the time of this
        /// call.</returns>
        public static TimeSpan GetElapsedTime(long startingTimestamp) =>
            TimeSpan.FromTicks((long)((Stopwatch.GetTimestamp() - startingTimestamp) * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));
    }

    extension(ValueTask)
    {
        /// <summary>Gets a task that has already completed successfully.</summary>
        public static ValueTask CompletedTask => default;
    }

    extension(Stream stream)
    {
        /// <summary>Writes a sequence of bytes to the current stream and advances the current position within this
        /// stream by the number of bytes written.</summary>
        /// <param name="buffer">A region of memory. This method copies the contents of this region to the current
        /// stream.</param>
        public void Write(ReadOnlySpan<byte> buffer)
        {
            byte[] array = buffer.ToArray();
            stream.Write(array, 0, array.Length);
        }
    }

    /// <summary>Deconstructs the current <see cref="KeyValuePair{TKey, TValue}"/>.</summary>
    /// <param name="pair">The pair to deconstruct.</param>
    /// <param name="key">The key of the current <see cref="KeyValuePair{TKey, TValue}"/>.</param>
    /// <param name="value">The value of the current <see cref="KeyValuePair{TKey, TValue}"/>.</param>
    /// <typeparam name="TKey">The type of the key.</typeparam>
    /// <typeparam name="TValue">The type of the value.</typeparam>
    public static void Deconstruct<TKey, TValue>(this KeyValuePair<TKey, TValue> pair, out TKey key, out TValue value)
    {
        key = pair.Key;
        value = pair.Value;
    }
}
