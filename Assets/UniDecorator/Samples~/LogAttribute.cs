using UnityEngine;

namespace UniDecorator
{
    /// <summary>
    /// Sample decorator (not part of the library runtime).
    /// Copy this file into your own project to use it.
    ///
    /// Logs a message before calling the decorated method.
    /// One definition covers void and value-returning methods with
    /// any argument list.
    /// </summary>
    public sealed class LogAttribute : DecoratorAttribute
    {
        private readonly string _message;

        public LogAttribute(string message = null)
        {
            _message = message;
        }

        public override void Decorate(InvocationContext ctx)
        {
            Debug.Log(_message ?? "Decorate");
            ctx.Proceed();
        }
    }
}
