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
        public void Decorate(Action proceed, DecoratorContext context)
        {
            Recorder.Events.Add("enter:" + context.MethodName);
            proceed();
            Recorder.Events.Add("exit:" + context.MethodName);
        }

        public TResult Decorate<TResult>(Func<TResult> proceed, DecoratorContext context)
        {
            Recorder.Events.Add("enter:" + context.MethodName);
            var result = proceed();
            Recorder.Events.Add("exit:" + context.MethodName);
            return result;
        }
    }

    public sealed class AddBonusAttribute : DecoratorAttribute
    {
        // Form 1: typed arguments.
        public int Decorate(Func<int, int, int> proceed, int a, int b)
        {
            return proceed(a, b) + 10;
        }
    }

    public sealed class RecordArgsAttribute : DecoratorAttribute
    {
        public static object[] LastArgs;

        // Form 3: object fallback.
        public object Decorate(Func<object[], object> proceed, object[] args)
        {
            LastArgs = args;
            return proceed(args);
        }
    }

    public sealed class FirstAttribute : DecoratorAttribute
    {
        public void Decorate(Action proceed)
        {
            Recorder.Events.Add("first");
            proceed();
        }
    }

    public sealed class SecondAttribute : DecoratorAttribute
    {
        public void Decorate(Action proceed)
        {
            Recorder.Events.Add("second");
            proceed();
        }
    }

    public sealed class CountAttribute : DecoratorAttribute
    {
        public static int Calls;

        public TResult Decorate<TResult>(Func<TResult> proceed)
        {
            Calls++;
            return proceed();
        }
    }

    public sealed class SwallowAttribute : DecoratorAttribute
    {
        public static bool Caught;

        public void Decorate(Action proceed)
        {
            try
            {
                proceed();
            }
            catch
            {
                Caught = true;
            }
        }
    }

    public sealed class FullNameAttribute : DecoratorAttribute
    {
        public static string LastFullName;
        public static string LastDeclaringType;

        public void Decorate(Action proceed, DecoratorContext context)
        {
            LastFullName = context.FullName;
            LastDeclaringType = context.DeclaringTypeName;
            proceed();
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

        [FullName]
        public void Probe()
        {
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
    }

    public class DecoratorWeaverTests
    {
        private Subject _subject;

        [SetUp]
        public void SetUp()
        {
            Recorder.Events.Clear();
            RecordArgsAttribute.LastArgs = null;
            CountAttribute.Calls = 0;
            SwallowAttribute.Caught = false;
            FullNameAttribute.LastFullName = null;
            FullNameAttribute.LastDeclaringType = null;
            _subject = new Subject();
        }

        [Test]
        public void Form2_Void_RunsAroundBody_WithOriginalMethodName()
        {
            _subject.VoidNoArgs();
            Assert.AreEqual(
                new[] { "enter:VoidNoArgs", "body", "exit:VoidNoArgs" },
                Recorder.Events.ToArray());
        }

        [Test]
        public void Form2_Return_PassesResultThrough()
        {
            var result = _subject.Add(2, 3);
            Assert.AreEqual(5, result);
            Assert.AreEqual(
                new[] { "enter:Add", "exit:Add" },
                Recorder.Events.ToArray());
        }

        [Test]
        public void Form1_TypedArguments_CanModifyResult()
        {
            Assert.AreEqual(15, _subject.AddWithBonus(2, 3));
        }

        [Test]
        public void Form3_ObjectFallback_ReceivesBoxedArgs()
        {
            var result = _subject.Join(2, "ab");
            Assert.AreEqual("2:ab", result);
            Assert.AreEqual(new object[] { 2, "ab" }, RecordArgsAttribute.LastArgs);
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
        public void Context_CarriesDeclaringTypeAndFullName()
        {
            _subject.Probe();
            Assert.AreEqual("UniDecorator.Tests.Subject", FullNameAttribute.LastDeclaringType);
            Assert.AreEqual("UniDecorator.Tests.Subject.Probe", FullNameAttribute.LastFullName);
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
    }
}
