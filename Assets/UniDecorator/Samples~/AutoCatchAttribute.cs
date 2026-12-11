using System;
using UnityEngine;

namespace UniDecorator
{
    /// <summary>
    /// Sample decorator (not part of the library runtime).
    /// Copy this file into your own project to use it.
    ///
    /// Catches every exception thrown by the decorated method, logs it with
    /// <see cref="Debug.LogException(Exception)"/> and swallows it.
    /// Works on void and value-returning methods with any arguments:
    /// when the body throws, the result stays at its default value.
    /// The woven code is the same try/catch you would write by hand,
    /// with no delegate or closure allocation.
    /// </summary>
    public sealed class AutoCatchAttribute : DecoratorAttribute
    {
        /// <summary>Set to false to swallow silently: [AutoCatch(Log = false)]</summary>
        public bool Log { get; set; } = true;

        public override void Decorate(InvocationContext ctx)
        {
            try
            {
                ctx.Proceed();
            }
            catch (Exception e)
            {
                if (Log)
                    Debug.LogException(e);
            }
        }
    }
}
