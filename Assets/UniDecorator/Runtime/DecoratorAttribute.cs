using System;

namespace UniDecorator
{
    /// <summary>
    /// Base class for method decorators.
    ///
    /// A decorator is an attribute class that overrides Decorate:
    ///
    ///     public override void Decorate(InvocationContext ctx)
    ///     {
    ///         // before
    ///         ctx.Proceed();
    ///         // after
    ///     }
    ///
    /// At compile time the IL post processor moves the decorated method's
    /// body to a generated method and inlines the Decorate body into the
    /// shell that keeps the original name and signature. Every use of the
    /// InvocationContext placeholder is replaced with direct IL (see
    /// InvocationContext), so no delegate, closure, argument array or
    /// context object is allocated and no reflection is used at runtime.
    ///
    /// The same Decorate definition covers void and value-returning
    /// methods with any argument list. Arguments and the result are
    /// accessed through the context with compile-time type checking:
    /// ctx.Args[index].Get&lt;T&gt;(), ctx.Args["name"].Set(value),
    /// foreach (var arg in ctx.Args), ctx.GetResult&lt;T&gt;(),
    /// ctx.SetResult(value).
    ///
    /// Decorator instances are created once per decorated method and
    /// cached, so decorator classes must be stateless across calls
    /// (constructor arguments and named properties are fine).
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
    public abstract class DecoratorAttribute : Attribute
    {
        /// <summary>
        /// Wraps one invocation of the decorated method. Call
        /// ctx.Proceed() where the original body should run; it may be
        /// called zero times (skip), once, or many times (retry).
        /// </summary>
        public abstract void Decorate(InvocationContext ctx);
    }
}
