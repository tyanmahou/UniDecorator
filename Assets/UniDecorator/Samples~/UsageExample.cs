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
        // The original use case: any arguments, any return type.
        // One Decorate definition on AutoCatch covers every one of them,
        // and a throwing body leaves the result at its default value.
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

        [AutoCatch]
        public int Load(string slot)
        {
            // If this throws, Load returns default(int) instead.
            return 42;
        }

        [Log("Loading")]
        public int LoadWithLog(string slot)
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
    /// The context carries compile-time information about the decorated
    /// method (here: its original name), baked in as string constants
    /// by the weaver.
    /// </summary>
    public sealed class TraceAttribute : DecoratorAttribute
    {
        public override void Decorate(InvocationContext ctx)
        {
            Debug.Log("Entering " + ctx.MethodName);
            ctx.Proceed();
        }
    }

    /// <summary>
    /// A custom decorator, written in plain C#.
    /// Proceed may be called any number of times.
    /// </summary>
    public sealed class RetryAttribute : DecoratorAttribute
    {
        private readonly int _count;

        public RetryAttribute(int count)
        {
            _count = count;
        }

        public override void Decorate(InvocationContext ctx)
        {
            for (var i = 0; ; i++)
            {
                try
                {
                    ctx.Proceed();
                    return;
                }
                catch when (i < _count)
                {
                }
            }
        }
    }

    /// <summary>
    /// Inspecting all argument values: foreach over ctx.Args becomes a
    /// loop over a hidden index and each access a switch over the real
    /// arguments, so no object[] is ever created. Value-type arguments
    /// are boxed only because they are read as object here.
    /// </summary>
    public sealed class LogArgsAttribute : DecoratorAttribute
    {
        public override void Decorate(InvocationContext ctx)
        {
            foreach (var arg in ctx.Args)
                Debug.Log(arg.Name + ": " + arg.Get<object>());
            ctx.Proceed();
        }
    }

    /// <summary>
    /// Inspecting and rewriting a typed argument. The index and type are
    /// validated at weave time; a mismatch is a compile error.
    /// </summary>
    public sealed class RequirePositiveAttribute : DecoratorAttribute
    {
        public override void Decorate(InvocationContext ctx)
        {
            if (ctx.Args[0].Get<int>() <= 0)
                return; // Skip the call entirely; result stays default.
            ctx.Proceed();
        }
    }
}
