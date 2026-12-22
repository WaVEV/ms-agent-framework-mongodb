// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* .NET 5+ one-shot hashing helpers and CryptographicOperations, for older frameworks. */

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace System.Security.Cryptography;

[ExcludeFromCodeCoverage]
internal static class CryptographyPolyfills
{
    extension(SHA256)
    {
        /// <summary>Computes the SHA-256 hash of data.</summary>
        /// <param name="source">The data to hash.</param>
        /// <returns>The hash of the data.</returns>
        public static byte[] HashData(byte[] source)
        {
            using SHA256 sha256 = SHA256.Create();
            return sha256.ComputeHash(source);
        }
    }

    extension(HMACSHA256)
    {
        /// <summary>Computes the HMAC of data using the SHA-256 algorithm.</summary>
        /// <param name="key">The HMAC key.</param>
        /// <param name="source">The data to HMAC.</param>
        /// <returns>The HMAC of the data.</returns>
        public static byte[] HashData(byte[] key, byte[] source)
        {
            using HMACSHA256 hmac = new(key);
            return hmac.ComputeHash(source);
        }
    }
}

/// <summary>Provides support for some cryptographic primitives.</summary>
[ExcludeFromCodeCoverage]
internal static class CryptographicOperations
{
    /// <summary>Determines the equality of two byte sequences in an amount of time that depends on the length of the
    /// sequences, but not their values.</summary>
    /// <param name="left">The first buffer to compare.</param>
    /// <param name="right">The second buffer to compare.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> and <paramref name="right"/> have the same values
    /// for <see cref="ReadOnlySpan{T}.Length"/> and the same contents; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static bool FixedTimeEquals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        // NoOptimization because we want this method to be exactly as non-short-circuiting as written.
        // NoInlining because the NoOptimization would get lost if the method got inlined.
        if (left.Length != right.Length)
        {
            return false;
        }

        int length = left.Length;
        int accum = 0;

        for (int i = 0; i < length; i++)
        {
            accum |= left[i] - right[i];
        }

        return accum == 0;
    }
}
