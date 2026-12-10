using System;

namespace UniDecorator
{
    /// <summary>
    /// Base class for method decorators.
    ///
    /// A decorator is an attribute class that defines one or more public
    /// instance methods named "Decorate". At compile time the IL post
    /// processor inspects the decorated method's signature and selects the
    /// best matching Decorate overload, in this priority order:
    ///
    ///   Form 1 (typed arguments):
    ///     TResult Decorate<T1, TResult>(Func<T1, TResult> proceed, T1 arg)
    ///     void    Decorate<T1>(Action<T1> proceed, T1 arg)
    ///     (any arity; concrete non-generic overloads also work)
    ///
    ///   Form 2 (arguments pre-bound into proceed):
    ///     TResult Decorate<TResult>(Func<TResult> proceed)
    ///     void    Decorate(Action proceed)
    ///     One definition covers every method with that return kind,
    ///     regardless of its arguments.
    ///
    ///   Form 3 (object fallback, the Python *args equivalent):
    ///     object Decorate(Func<object[], object> proceed, object[] args)
    ///
    /// The selection, the generic instantiation and the attribute instance
    /// creation are all emitted as plain IL by the weaver. Nothing is
    /// resolved through reflection at runtime.
    ///
    /// Decorator instances are created once per decorated method and
    /// cached, so decorator classes must be stateless across calls
    /// (constructor arguments and named properties are fine).
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
    public abstract class DecoratorAttribute : Attribute
    {
    }
}
