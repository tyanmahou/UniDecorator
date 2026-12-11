using System;

namespace UniDecorator
{
    /// <summary>
    /// Placeholder for the argument list of the decorated method, obtained
    /// from InvocationContext.Args:
    ///
    ///     foreach (var arg in ctx.Args)
    ///         Debug.Log(arg.Name + ": " + arg.Get&lt;object&gt;());
    ///     var version = ctx.Args["version"];
    ///
    /// This type is never materialized and no argument array is created.
    /// Count becomes a baked constant, the indexers select one of the
    /// shell's parameters (validated at weave time for a constant index or
    /// a parameter name), and foreach becomes a loop over a hidden index
    /// local, so enumeration can never go out of range.
    ///
    /// It is a ref struct so the compiler prevents storing it, boxing it,
    /// capturing it in a lambda or holding it across an await. It also
    /// cannot be passed to a helper method: every use must appear directly
    /// in the Decorate body so the weaver can replace it. Calling any
    /// member on an unwoven ArgumentList throws.
    /// </summary>
    public ref struct ArgumentList
    {
        private static InvalidOperationException NotWoven()
        {
            return new InvalidOperationException(
                "ArgumentList is a compile-time placeholder and cannot be used " +
                "outside a woven Decorate method. Make sure the assembly containing " +
                "the decorated method references UniDecorator.Runtime so the IL post " +
                "processor weaves it.");
        }

        /// <summary>The number of arguments of the decorated method.</summary>
        public int Count => throw NotWoven();

        /// <summary>
        /// Selects the argument at the given index. With a constant index
        /// the weaver validates the range at compile time; a variable index
        /// is bounds-checked when the argument is accessed.
        /// </summary>
        public ArgumentContext this[int index] => throw NotWoven();

        /// <summary>
        /// Selects the argument with the given parameter name. The name
        /// must be a string constant and is validated at weave time.
        /// </summary>
        public ArgumentContext this[string name] => throw NotWoven();

        /// <summary>Enumerates the arguments in declaration order.</summary>
        public Enumerator GetEnumerator() => throw NotWoven();

        /// <summary>Placeholder enumerator for ArgumentList.</summary>
        public ref struct Enumerator
        {
            /// <summary>The argument at the current position.</summary>
            public ArgumentContext Current => throw NotWoven();

            /// <summary>Advances to the next argument.</summary>
            public bool MoveNext() => throw NotWoven();
        }
    }
}
