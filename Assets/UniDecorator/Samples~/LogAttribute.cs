using System;
using UnityEngine;

namespace UniDecorator
{
    /// <summary>
    /// Sample decorator (not part of the library runtime).
    /// Copy this file into your own project to use it.
    ///
    /// Logs a message before calling the decorated method.
    /// Covers both void methods and value-returning methods through the
    /// Form 2 (pre-bound proceed) overloads, for any argument list.
    /// </summary>
    public sealed class LogAttribute : DecoratorAttribute
    {
        private readonly string _message;

        public LogAttribute(string message = null)
        {
            _message = message;
        }

        public void Decorate(Action proceed)
        {
            Debug.Log(_message ?? "Decorate");
            proceed();
        }

        public TResult Decorate<TResult>(Func<TResult> proceed)
        {
            Debug.Log(_message ?? "Decorate");
            return proceed();
        }
    }
}
