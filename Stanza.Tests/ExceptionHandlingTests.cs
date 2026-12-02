// language: C#, file: ExceptionHandlingTests.cs, runtime: .NET 9, target: Windows 10/11 x64
using System;
using Xunit;

namespace Stanza.Tests;

public class ExceptionHandlingTests
{
    [Fact]
    public void IsFatalException_ReturnsFalse_ForStandardNonFatalExceptions()
    {
        Assert.False(App.IsFatalException(new InvalidOperationException("test")));
        Assert.False(App.IsFatalException(new ArgumentNullException("param")));
        Assert.False(App.IsFatalException(new TimeoutException("timed out")));
    }

    [Fact]
    public void IsFatalException_ReturnsTrue_ForFatalExceptions()
    {
        Assert.True(App.IsFatalException(new OutOfMemoryException()));
        Assert.True(App.IsFatalException(new BadImageFormatException()));
        Assert.True(App.IsFatalException(new AccessViolationException()));
        Assert.True(App.IsFatalException(new TypeInitializationException("Foo", new Exception())));
    }

    [Fact]
    public void IsFatalException_ReturnsTrue_WhenFatalExceptionIsNestedOrAggregated()
    {
        var nested = new Exception("wrapper", new OutOfMemoryException());
        Assert.True(App.IsFatalException(nested));

        var agg = new AggregateException(new InvalidOperationException(), new OutOfMemoryException());
        Assert.True(App.IsFatalException(agg));
    }
}
