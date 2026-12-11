using System;

namespace UniDecorator
{
    /// <summary>
    /// Placeholder for one argument of the decorated method, obtained from
    /// InvocationContext.Args:
    ///
    ///     var slot = ctx.Args[0];
    ///     Debug.Log(slot.Name + ": " + slot.Get&lt;string&gt;());
    ///     slot.Set("default");
    ///
    /// Like InvocationContext, this type is never materialized. The weaver
    /// replaces every member use with direct IL against the decorated
    /// method's shell parameters: Name/Type/TypeName/Index become baked
    /// constants (or a switch when the index is variable), Get reads the
    /// shell argument and Set writes it, so the next Proceed call sees the
    /// new value.
    ///
    /// With a constant index or a parameter name, the index and the type
    /// passed to Get/Set are validated at weave time and a mismatch is a
    /// compile error. With a variable index the access becomes a switch
    /// over the real arguments: an out-of-range index throws
    /// ArgumentOutOfRangeException and reading an argument as an
    /// incompatible type throws InvalidCastException. Boxing only occurs
    /// where the decorator itself asks for the value as object.
    ///
    /// It is a ref struct so the compiler prevents storing it, boxing it,
    /// capturing it in a lambda or holding it across an await. It also
    /// cannot be passed to a helper method: every use must appear directly
    /// in the Decorate body so the weaver can replace it. Calling any
    /// member on an unwoven ArgumentContext throws.
    /// </summary>
    public ref struct ArgumentContext
    {
        private static InvalidOperationException NotWoven()
        {
            return new InvalidOperationException(
                "ArgumentContext is a compile-time placeholder and cannot be used " +
                "outside a woven Decorate method. Make sure the assembly containing " +
                "the decorated method references UniDecorator.Runtime so the IL post " +
                "processor weaves it.");
        }

        /// <summary>The zero-based index of this argument.</summary>
        public int Index => throw NotWoven();

        /// <summary>The parameter name of this argument, e.g. "slot".</summary>
        public string Name => throw NotWoven();

        /// <summary>The declared type of this argument.</summary>
        public Type Type => throw NotWoven();

        /// <summary>The full name of the declared type of this argument.</summary>
        public string TypeName => throw NotWoven();

        /// <summary>
        /// Reads the current value of this argument. The type is validated
        /// at weave time when the index is constant or named.
        /// </summary>
        public T Get<T>() => throw NotWoven();

        /// <summary>
        /// Writes this argument. The new value is used by the next Proceed
        /// call. The type is validated at weave time when the index is
        /// constant or named.
        /// </summary>
        public void Set<T>(T value) => throw NotWoven();
    }
}
