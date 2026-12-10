using System;
using UniDecorator;
using UnityEngine;

class MyLogAttribute : DecoratorAttribute
{
    public void Decorate(Action func, DecoratorContext context)
    {
        Debug.Log($"{context.MethodName}");
        func();
    }
}
public sealed class MeasureAttribute : DecoratorAttribute
{
    public void Decorate(Action func, DecoratorContext context)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Debug.Log($"{context.MethodName}: stopwatch");
        func();
        stopwatch.Stop();
        Debug.Log($"{context.MethodName}: {stopwatch.ElapsedMilliseconds} ms");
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