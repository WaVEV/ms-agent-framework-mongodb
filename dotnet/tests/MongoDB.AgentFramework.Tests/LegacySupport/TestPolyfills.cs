#if NETFRAMEWORK
// .NET Core / .NET 5+ BCL members the tests use, for the net472 test target (Windows only). Each matches the behaviour
// of the member it stands in for. The library's own net472 shims (src/LegacySupport/) are visible here too, through
// InternalsVisibleTo.

using System.Reflection;
using System.Security.Cryptography;

#pragma warning disable IDE0130 // Namespace does not match folder structure: in System so no using is needed.
namespace System;

internal static class TestPolyfills
{
    extension(DateTimeOffset)
    {
        public static DateTimeOffset UnixEpoch => new(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    extension(ValueTask)
    {
        public static ValueTask<TResult> FromResult<TResult>(TResult result) => new(result);
    }

    extension(Task task)
    {
        public async Task WaitAsync(CancellationToken cancellationToken)
        {
            if (task.IsCompleted || !cancellationToken.CanBeCanceled)
            {
                await task.ConfigureAwait(false);
                return;
            }

            var cancelled = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(static state => ((TaskCompletionSource<object?>)state!).TrySetResult(null), cancelled))
            {
                if (await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false) != task)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }

            await task.ConfigureAwait(false);
        }
    }

    extension(File)
    {
        public static Task<string> ReadAllTextAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(File.ReadAllText(path));
        }
    }

    extension(RandomNumberGenerator)
    {
        public static byte[] GetBytes(int count)
        {
            byte[] bytes = new byte[count];
            using RandomNumberGenerator random = RandomNumberGenerator.Create();
            random.GetBytes(bytes);
            return bytes;
        }
    }

    extension(Array)
    {
        public static void Clear(Array array)
        {
            ArgumentNullException.ThrowIfNull(array);
            Array.Clear(array, 0, array.Length);
        }
    }

    extension(Type type)
    {
        public MethodInfo? GetMethod(string name, int genericParameterCount, Type[] types) =>
            type.GetMethods().SingleOrDefault(method =>
                method.Name == name &&
                method.GetGenericArguments().Length == genericParameterCount &&
                method.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(types));
    }

    public static IOrderedEnumerable<T> Order<T>(this IEnumerable<T> source) => source.OrderBy(static item => item);

    public static IOrderedEnumerable<T> Order<T>(this IEnumerable<T> source, IComparer<T>? comparer) =>
        source.OrderBy(static item => item, comparer);
}

#endif
