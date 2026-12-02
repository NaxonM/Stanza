// language: C#, file: SingleInstanceTests.cs, runtime: .NET 9, target: Windows 10/11 x64
using System.Threading;
using Xunit;

namespace Stanza.Tests;

public class SingleInstanceTests
{
    [Fact]
    public void NamedMutex_WhenAcquired_PreventsSecondAcquisition()
    {
        string mutexName = @"Local\Stanza-test-mutex-" + Guid.NewGuid();

        using var m1 = new Mutex(true, mutexName, out bool created1);
        Assert.True(created1);

        using var m2 = new Mutex(true, mutexName, out bool created2);
        Assert.False(created2);

        m1.ReleaseMutex();
    }

    [Fact]
    public void EventWaitHandle_SignalsAcrossHandles()
    {
        string eventName = @"Local\Stanza-test-event-" + Guid.NewGuid();

        using var receiver = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);

        using var sender = EventWaitHandle.OpenExisting(eventName);
        bool signaled = sender.Set();
        Assert.True(signaled);

        bool received = receiver.WaitOne(TimeSpan.FromSeconds(2));
        Assert.True(received);
    }
}
