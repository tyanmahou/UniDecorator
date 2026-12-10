using System;
using UniDecorator;
using UnityEngine;

namespace UniDecorator.Samples
{
    /// <summary>
    /// Usage examples. Copy the pieces you need into your own assembly
    /// (your assembly must reference UniDecorator.Runtime).
    /// </summary>
    public class UsageExample : MonoBehaviour
    {
        // The original use case: void methods with all kinds of arguments.
        // One Form 2 Decorate on AutoCatch covers every one of them.
        [AutoCatch]
        public void Save(string slot, int version)
        {
            // Any exception here is logged and swallowed.
        }

        [AutoCatch(Log = false)]
        public void TryFlush(float timeout, bool force)
        {
            // Exceptions are swallowed silently.
        }

        [Log("Loading")]
        public int Load(string slot)
        {
            return 42;
        }

        [Retry(3)]
        public void Connect(string address, int port)
        {
            // Retried up to 3 additional times on exception.
        }
    }

    /// <summary>
    /// Form 2 + DecoratorContext: the trailing context parameter receives
    /// compile-time information about the decorated method (here: its
    /// original name), baked in as string constants by the weaver.
    /// </summary>
    public sealed class TraceAttribute : DecoratorAttribute
    {
        public void Decorate(Action proceed, DecoratorContext context)
        {
            Debug.Log("Entering " + context.MethodName);
            proceed();
        }
    }

    /// <summary>
    /// A custom decorator, written in plain C#.
    /// Form 2 overloads only, so it applies to any argument list.
    /// </summary>
    public sealed class RetryAttribute : DecoratorAttribute
    {
        private readonly int _count;

        public RetryAttribute(int count)
        {
            _count = count;
        }

        public void Decorate(Action proceed)
        {
            for (var i = 0; ; i++)
            {
                try
                {
                    proceed();
                    return;
                }
                catch when (i < _count)
                {
                }
            }
        }

        public TResult Decorate<TResult>(Func<TResult> proceed)
        {
            for (var i = 0; ; i++)
            {
                try
                {
                    return proceed();
                }
                catch when (i < _count)
                {
                }
            }
        }
    }

    /// <summary>
    /// A Form 3 (object fallback) decorator: the right tool when the
    /// decorator actually wants to inspect all argument values.
    /// </summary>
    public sealed class LogArgsAttribute : DecoratorAttribute
    {
        public object Decorate(Func<object[], object> proceed, object[] args)
        {
            Debug.Log("args: " + string.Join(", ", args));
            return proceed(args);
        }
    }

    /// <summary>
    /// A Form 1 (typed arguments) decorator: arguments arrive typed,
    /// with no boxing. One overload per arity you want to support.
    /// </summary>
    public sealed class RequirePositiveAttribute : DecoratorAttribute
    {
        public void Decorate<T1>(Action<T1> proceed, T1 arg)
        {
            if (arg is int i && i <= 0)
                return; // Skip the call entirely.
            proceed(arg);
        }
    }
}
