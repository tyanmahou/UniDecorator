using System;

namespace UniDecorator
{
    /// <summary>
    /// Placeholder passed to a decorator's Decorate method:
    ///
    ///     public override void Decorate(InvocationContext ctx)
    ///     {
    ///         Debug.Log(ctx.MethodName);
    ///         foreach (var arg in ctx.Args)
    ///             Debug.Log(arg.Name + ": " + arg.Get&lt;object&gt;());
    ///         ctx.Proceed();
    ///     }
    ///
    /// This type is never materialized at runtime. The weaver inlines the
    /// Decorate body into the decorated method's shell and replaces every
    /// use of the context with direct IL:
    ///
    ///   ctx.Proceed()          -> direct call to the original body
    ///   ctx.Args               -> the shell's parameters (see ArgumentList)
    ///   ctx.GetResult&lt;T&gt;()    -> read of the result local
    ///   ctx.SetResult(value)   -> write to the result local
    ///   ctx.MethodName etc.    -> baked string constants
    ///
    /// Because nothing is allocated for the context, the proceed call or
    /// the arguments, a woven decorator costs the same as the equivalent
    /// hand-written wrapper. Boxing only occurs where the decorator itself
    /// asks for an argument or result as object.
    ///
    /// The context is a ref struct so the compiler itself prevents storing
    /// it, boxing it, capturing it in a lambda or holding it across an
    /// await. It also cannot be passed to a helper method: every use must
    /// appear directly in the Decorate body so the weaver can replace it.
    /// Calling any member on an unwoven context throws.
    /// </summary>
    public ref struct InvocationContext
    {
        private static InvalidOperationException NotWoven()
        {
            return new InvalidOperationException(
                "InvocationContext is a compile-time placeholder and cannot be used " +
                "outside a woven Decorate method. Make sure the assembly containing " +
                "the decorated method references UniDecorator.Runtime so the IL post " +
                "processor weaves it.");
        }

        /// <summary>The decorated method's original name, e.g. "Start".</summary>
        public string MethodName => throw NotWoven();

        /// <summary>The full name of the type declaring the decorated method.</summary>
        public string DeclaringTypeName => throw NotWoven();

        /// <summary>"DeclaringTypeName.MethodName".</summary>
        public string MethodFullName => throw NotWoven();

        /// <summary>
        /// The arguments of the decorated method as an array-like
        /// placeholder list. Supports Count, index/name indexers and
        /// foreach; see ArgumentList.
        /// </summary>
        public ArgumentList Args => throw NotWoven();

        /// <summary>
        /// Calls the original method body with the current argument values
        /// and stores its return value as the result. May be called zero
        /// times (skip), once, or many times (retry). If the body throws,
        /// the result keeps its previous value (default at first).
        /// </summary>
        public void Proceed() => throw NotWoven();

        /// <summary>
        /// Reads the current result: the value returned by the last Proceed
        /// call, or default if Proceed has not completed yet.
        /// </summary>
        public T GetResult<T>() => throw NotWoven();

        /// <summary>Replaces the result returned by the decorated method.</summary>
        public void SetResult<T>(T value) => throw NotWoven();
    }
}
