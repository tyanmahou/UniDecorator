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
    ///
    /// Implemented with a single Form 2 Decorate (arguments pre-bound), so
    /// it can be applied to any void method whatever its arguments are.
    /// Methods with a return value need their own decorator for now
    /// (return a fallback from a Form 2 generic Decorate instead).
    /// </summary>
    public sealed class AutoCatchAttribute : DecoratorAttribute
    {
        /// <summary>Set to false to swallow silently: [AutoCatch(Log = false)]</summary>
        public bool Log { get; set; } = true;

        public void Decorate(Action proceed)
        {
            try
            {
                proceed();
            }
            catch (Exception e)
            {
                if (Log)
                    Debug.LogException(e);
            }
        }
    }
}
