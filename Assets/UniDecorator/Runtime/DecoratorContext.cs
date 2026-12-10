namespace UniDecorator
{
    /// <summary>
    /// Compile-time information about the decorated method, handed to a
    /// Decorate overload that declares it as its last parameter:
    ///
    ///     public void Decorate(Action proceed, DecoratorContext context)
    ///     {
    ///         Debug.Log(context.MethodName);
    ///     }
    ///
    /// The values are baked in as string constants by the weaver, so this
    /// costs nothing at runtime and uses no reflection. Works with all
    /// three Decorate forms; the parameter is always the last one.
    /// </summary>
    public readonly struct DecoratorContext
    {
        public DecoratorContext(string methodName, string declaringTypeName, string fullName)
        {
            MethodName = methodName;
            DeclaringTypeName = declaringTypeName;
            FullName = fullName;
        }

        /// <summary>The decorated method's name, e.g. "AAA".</summary>
        public string MethodName { get; }

        /// <summary>The full name of the type declaring the method.</summary>
        public string DeclaringTypeName { get; }

        /// <summary>"DeclaringTypeName.MethodName".</summary>
        public string FullName { get; }
    }
}
