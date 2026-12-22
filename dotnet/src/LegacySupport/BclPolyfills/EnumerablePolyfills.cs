// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* .NET Core 2.0+ LINQ operators this library uses, for older frameworks. */

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace System.Linq;

[ExcludeFromCodeCoverage]
internal static class EnumerablePolyfills
{
    /// <summary>Returns a new enumerable collection that contains the last <paramref name="count"/> elements from
    /// <paramref name="source"/>.</summary>
    /// <param name="source">An enumerable collection instance.</param>
    /// <param name="count">The number of elements to take from the end of the collection.</param>
    /// <typeparam name="TSource">The type of the elements in the enumerable collection.</typeparam>
    /// <returns>A new enumerable collection that contains the last <paramref name="count"/> elements from
    /// <paramref name="source"/>.</returns>
    public static IEnumerable<TSource> TakeLast<TSource>(this IEnumerable<TSource> source, int count)
    {
        ArgumentNullException.ThrowIfNull(source);
        return count <= 0 ? [] : TakeLastIterator(source, count);
    }

    private static IEnumerable<TSource> TakeLastIterator<TSource>(IEnumerable<TSource> source, int count)
    {
        Queue<TSource> queue = new(count);
        foreach (TSource item in source)
        {
            if (queue.Count == count)
            {
                queue.Dequeue();
            }

            queue.Enqueue(item);
        }

        foreach (TSource item in queue)
        {
            yield return item;
        }
    }
}
