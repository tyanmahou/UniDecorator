using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace UniDecorator.Tests
{
    // Behavioural tests for the weaver. This assembly references
    // UniDecorator.Runtime, so the IL post processor weaves the methods
    // below; the tests then assert the observable behaviour. If weaving
    // silently did nothing, most of these tests fail.

    public static class Recorder
    {
        public static readonly List<string> Events = new List<string>();
    }

    public sealed class TraceAttribute : DecoratorAttribute
    {
        public override void Decorate(InvocationContext ctx)
        {
            Recorder.Events.Add("enter:" + ctx.MethodName);
            ctx.Proceed();
            Recorder.Events.Add("exit:" + ctx.MethodName);
        }
    }

    public sealed class AddBonusAttribute : DecoratorAttribute
    {
        public override void Decorate(InvocationContext ctx)
        {
            ctx.Proceed();
            ctx.SetResult(ctx.GetResult<int>() + 10);
        }
    }

    public sealed class RecordArgsAttribute : DecoratorAttribute
    {
        public static readonly List<object> LastArgs = new List<object>();
        public static readonly List<string> LastArgNames = new List<string>();
        public static readonly List<int> LastArgIndexes = new List<int>();
        public static readonly List<string> LastArgTypes = new List<string>();

        public override void Decorate(InvocationContext ctx)
        {
            foreach (var arg in ctx.Args)
            {
                LastArgIndexes.Add(arg.Index);
                LastArgNames.Add(arg.Name);
                LastArgTypes.Add(arg.Type.Name + "/" + arg.TypeName);
                LastArgs.Add(arg.Get<object>());
            }
            ctx.Proceed();
        }
    }

    public sealed class DescribeArgAttribute : DecoratorAttribute
    {
        public static string Description;

        public override void Decorate(InvocationContext ctx)
        {
            var slot = ctx.Args[0];
            Description = slot.Index + ":" + slot.Name + ":" + slot.Type.Name +
                          ":" + slot.TypeName + ":" + slot.Get<string>();
            var version = ctx.Args["version"];
            version.Set(version.Get<int>() + 1);
            ctx.Proceed();
        }
    }

    public sealed class UpperByIndexAttribute : DecoratorAttribute
    {
        public override void Decorate(InvocationContext ctx)
        {
            for (var i = 0; i < ctx.Args.Count; i++)
                ctx.Args[i].Set(ctx.Args[i].Get<string>().ToUpperInvariant());
            ctx.Proceed();
        }
    }

    public sealed class UpperByForeachAttribute : DecoratorAttribute
    {
        public override void Decorate(InvocationContext ctx)
        {
            foreach (var arg in ctx.Args)
                arg.Set(arg.Get<string>().ToUpperInvariant());
            ctx.Proceed();
        }
    }

    public sealed class SwapArgsAttribute : DecoratorAttribute
    {
        public override void Decorate(InvocationContext ctx)
        {
            var firstArg = ctx.Args[0];
            var secondArg = ctx.Args["second"];
            var first = firstArg.Get<string>();
            var second = secondArg.Get<string>();
            firstArg.Set(second);
            secondArg.Set(first);
            ctx.Proceed();
        }
    }

    public sealed class RequirePositiveAttribute : DecoratorAttribute
    {
        public override void Decorate(InvocationContext ctx)
        {
            if (ctx.Args[0].Get<int>() <= 0)
                return;
            ctx.Proceed();
        }
    }

    public sealed class FirstAttribute : DecoratorAttribute
    {
        public override void Decorate(InvocationContext ctx)
        {
            Recorder.Events.Add("first");
            ctx.Proceed();
        }
    }

    public sealed class SecondAttribute : DecoratorAttribute
    {
        public override void Decorate(InvocationContext ctx)
        {
            Recorder.Events.Add("second");
            ctx.Proceed();
        }
    }

    public sealed class CountAttribute : DecoratorAttribute
    {
        public static int Calls;

        public override void Decorate(InvocationContext ctx)
        {
            Calls++;
            ctx.Proceed();
        }
    }

    public sealed class SwallowAttribute : DecoratorAttribute
    {
        public static bool Caught;

        public override void Decorate(InvocationContext ctx)
        {
            try
            {
                ctx.Proceed();
            }
            catch
            {
                Caught = true;
            }
        }
    }

    public sealed class MethodFullNameAttribute : DecoratorAttribute
    {
        public static string LastMethodFullName;
        public static string LastDeclaringType;

        public override void Decorate(InvocationContext ctx)
        {
            LastMethodFullName = ctx.MethodFullName;
            LastDeclaringType = ctx.DeclaringTypeName;
            ctx.Proceed();
        }
    }

    public sealed class PrefixAttribute : DecoratorAttribute
    {
        private readonly string _prefix;

        public PrefixAttribute(string prefix)
        {
            _prefix = prefix;
        }

        public string Suffix { get; set; } = "";

        public override void Decorate(InvocationContext ctx)
        {
            Recorder.Events.Add(_prefix + ctx.MethodName + Suffix);
            ctx.Proceed();
        }
    }

    public class Subject
    {
        [Trace]
        public void VoidNoArgs()
        {
            Recorder.Events.Add("body");
        }

        [Trace]
        public int Add(int a, int b)
        {
            return a + b;
        }

        [AddBonus]
        public int AddWithBonus(int a, int b)
        {
            return a + b;
        }

        [RecordArgs]
        public string Join(int n, string s)
        {
            return n + ":" + s;
        }

        [SwapArgs]
        public string Pair(string first, string second)
        {
            return first + "/" + second;
        }

        [DescribeArg]
        public string Describe(string slot, int version)
        {
            return slot + "/" + version;
        }

        [UpperByIndex]
        public string UpperPair(string a, string b)
        {
            return a + "/" + b;
        }

        [UpperByForeach]
        public string UpperPairForeach(string a, string b)
        {
            return a + "/" + b;
        }

        [RequirePositive]
        public int Double(int n)
        {
            return n * 2;
        }

        [First]
        [Second]
        public void Chained()
        {
            Recorder.Events.Add("body");
        }

        [Count]
        public int Factorial(int n)
        {
            return n <= 1 ? 1 : n * Factorial(n - 1);
        }

        [Trace]
        public static void StaticPing()
        {
            Recorder.Events.Add("body");
        }

        [MethodFullName]
        public void Probe()
        {
        }

        [Prefix(">>", Suffix = "<<")]
        public void Prefixed()
        {
            Recorder.Events.Add("body");
        }

        [Trace]
        public void Throws()
        {
            throw new InvalidOperationException("boom");
        }

        [Swallow]
        public void ThrowsSwallowed()
        {
            throw new InvalidOperationException("boom");
        }

        [Swallow]
        public int ThrowsWithResult()
        {
            throw new InvalidOperationException("boom");
        }
    }

    public class DecoratorWeaverTests
    {
        private Subject _subject;

        [SetUp]
        public void SetUp()
        {
            Recorder.Events.Clear();
            RecordArgsAttribute.LastArgs.Clear();
            RecordArgsAttribute.LastArgNames.Clear();
            RecordArgsAttribute.LastArgIndexes.Clear();
            RecordArgsAttribute.LastArgTypes.Clear();
            DescribeArgAttribute.Description = null;
            CountAttribute.Calls = 0;
            SwallowAttribute.Caught = false;
            MethodFullNameAttribute.LastMethodFullName = null;
            MethodFullNameAttribute.LastDeclaringType = null;
            _subject = new Subject();
        }

        [Test]
        public void Void_RunsAroundBody_WithOriginalMethodName()
        {
            _subject.VoidNoArgs();
            Assert.AreEqual(
                new[] { "enter:VoidNoArgs", "body", "exit:VoidNoArgs" },
                Recorder.Events.ToArray());
        }

        [Test]
        public void Return_PassesResultThrough()
        {
            var result = _subject.Add(2, 3);
            Assert.AreEqual(5, result);
            Assert.AreEqual(
                new[] { "enter:Add", "exit:Add" },
                Recorder.Events.ToArray());
        }

        [Test]
        public void Result_CanBeModified()
        {
            Assert.AreEqual(15, _subject.AddWithBonus(2, 3));
        }

        [Test]
        public void VariableIndex_ReadsAllArgs()
        {
            var result = _subject.Join(2, "ab");
            Assert.AreEqual("2:ab", result);
            Assert.AreEqual(new object[] { 2, "ab" }, RecordArgsAttribute.LastArgs.ToArray());
            Assert.AreEqual(new[] { "n", "s" }, RecordArgsAttribute.LastArgNames.ToArray());
            Assert.AreEqual(new[] { 0, 1 }, RecordArgsAttribute.LastArgIndexes.ToArray());
            Assert.AreEqual(
                new[] { "Int32/System.Int32", "String/System.String" },
                RecordArgsAttribute.LastArgTypes.ToArray());
        }

        [Test]
        public void ArgumentContext_CarriesMetadata_AndNameIndexerSets()
        {
            var result = _subject.Describe("save", 2);
            Assert.AreEqual("save/3", result);
            Assert.AreEqual("0:slot:String:System.String:save",
                DescribeArgAttribute.Description);
        }

        [Test]
        public void VariableIndex_CanSetAllArgs()
        {
            Assert.AreEqual("A/BB", _subject.UpperPair("a", "bb"));
        }

        [Test]
        public void Foreach_CanSetAllArgs()
        {
            Assert.AreEqual("A/BB", _subject.UpperPairForeach("a", "bb"));
        }

        [Test]
        public void Args_CanBeSwapped_ByIndexAndName()
        {
            Assert.AreEqual("b/a", _subject.Pair("a", "b"));
        }

        [Test]
        public void SkippingProceed_ReturnsDefault()
        {
            Assert.AreEqual(6, _subject.Double(3));
            Assert.AreEqual(0, _subject.Double(-1));
        }

        [Test]
        public void Chaining_OutermostFirst()
        {
            _subject.Chained();
            Assert.AreEqual(
                new[] { "first", "second", "body" },
                Recorder.Events.ToArray());
        }

        [Test]
        public void Recursion_GoesThroughWrapper()
        {
            var result = _subject.Factorial(3);
            Assert.AreEqual(6, result);
            Assert.AreEqual(3, CountAttribute.Calls);
        }

        [Test]
        public void StaticMethod_IsDecorated()
        {
            Subject.StaticPing();
            Assert.AreEqual(
                new[] { "enter:StaticPing", "body", "exit:StaticPing" },
                Recorder.Events.ToArray());
        }

        [Test]
        public void Context_CarriesDeclaringTypeAndMethodFullName()
        {
            _subject.Probe();
            Assert.AreEqual("UniDecorator.Tests.Subject", MethodFullNameAttribute.LastDeclaringType);
            Assert.AreEqual("UniDecorator.Tests.Subject.Probe", MethodFullNameAttribute.LastMethodFullName);
        }

        [Test]
        public void AttributeArguments_AndPrivateFields_Work()
        {
            _subject.Prefixed();
            Assert.AreEqual(
                new[] { ">>Prefixed<<", "body" },
                Recorder.Events.ToArray());
        }

        [Test]
        public void Exception_Propagates_WhenDecoratorDoesNotCatch()
        {
            Assert.Throws<InvalidOperationException>(() => _subject.Throws());
        }

        [Test]
        public void CatchingDecorator_SwallowsException()
        {
            Assert.DoesNotThrow(() => _subject.ThrowsSwallowed());
            Assert.IsTrue(SwallowAttribute.Caught);
        }

        [Test]
        public void CatchingDecorator_ReturnsDefaultResult()
        {
            Assert.AreEqual(0, _subject.ThrowsWithResult());
            Assert.IsTrue(SwallowAttribute.Caught);
        }
    }
}
