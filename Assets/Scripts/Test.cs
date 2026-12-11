using UniDecorator;
using UnityEngine;

class MyLogAttribute : DecoratorAttribute
{
    public override void Decorate(InvocationContext ctx)
    {
        Debug.Log(ctx.MethodName);
        ctx.Proceed();
    }
}

public sealed class MeasureAttribute : DecoratorAttribute
{
    public override void Decorate(InvocationContext ctx)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Debug.Log(ctx.MethodName + ": stopwatch");
        ctx.Proceed();
        stopwatch.Stop();
        Debug.Log(ctx.MethodName + ": " + stopwatch.ElapsedMilliseconds + " ms");
    }
}

public sealed class Test : MonoBehaviour
{
    [Measure, MyLog]
    void Start()
    {
        Debug.Log("Hello");
    }
}
