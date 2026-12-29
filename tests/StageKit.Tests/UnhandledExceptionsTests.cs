using System.Reflection;
using StageKit.Extensions;

namespace StageKit.Tests;

public sealed class UnhandledExceptionsTests
{
    private sealed class RecordingSavable(List<string> calls) : StageKit.Interfaces.ISavable
    {
        public void Save() => calls.Add("save");
    }

    [Fact]
    public void TryHandleCrashReport_WhenHandlerThrows_ReportsAsNotHandled()
    {
        // The full path ends in Environment.Exit, so only the handler step can run in-process.
        var method = typeof(UnhandledExceptions).GetMethod(
            "TryHandleCrashReport", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var original = UnhandledExceptions.HandleCrashReport;
        var report = new CrashReport(new InvalidOperationException("crash"), "test");

        try
        {
            UnhandledExceptions.HandleCrashReport = _ => throw new InvalidOperationException("handler failed");
            Assert.False(Assert.IsType<bool>(method.Invoke(null, [report])));

            UnhandledExceptions.HandleCrashReport = _ => true;
            Assert.True(Assert.IsType<bool>(method.Invoke(null, [report])));
        }
        finally
        {
            UnhandledExceptions.HandleCrashReport = original;
        }
    }

    [Fact]
    public void CanIgnoreException_WhenRegisteredBaseTypeMatches_ReturnsTrue()
    {
        try
        {
            UnhandledExceptions.IgnoredExceptionList.Add(typeof(IOException));

            var result = UnhandledExceptions.CanIgnoreException(new DirectoryNotFoundException("missing"));

            Assert.True(result);
        }
        finally
        {
            UnhandledExceptions.IgnoredExceptionList.Remove(typeof(IOException));
        }
    }

    [Fact]
    public void CanIgnoreException_WhenAggregateContainsNonIgnoredException_ReturnsFalse()
    {
        try
        {
            UnhandledExceptions.IgnoredExceptionList.Add(typeof(IOException));
            var exception = new AggregateException(
                new IOException("ignored"),
                new InvalidOperationException("fatal"));

            Assert.False(UnhandledExceptions.CanIgnoreException(exception));
        }
        finally
        {
            UnhandledExceptions.IgnoredExceptionList.Remove(typeof(IOException));
        }
    }

    [Fact]
    public void CanIgnoreException_WhenMessageFragmentMatchesInnerException_ReturnsTrue()
    {
        const string fragment = "known benign";

        try
        {
            UnhandledExceptions.IgnoredExceptionMessages.Add(fragment);
            var exception = new InvalidOperationException(
                "outer",
                new ArgumentException("this is known benign"));

            var result = UnhandledExceptions.CanIgnoreException(exception);

            Assert.True(result);
        }
        finally
        {
            UnhandledExceptions.IgnoredExceptionMessages.Remove(fragment);
        }
    }

    [Fact]
    public void EnumerateExceptions_WhenUsingDefaultTraversal_ReturnsExceptionTreeInDepthFirstPreOrder()
    {
        var exception = new AggregateException(
            new InvalidOperationException("first", new IOException("first child")),
            new AggregateException(new ArgumentException("second")));

        var exceptionTypes = exception
            .EnumerateExceptions()
            .Select(item => item.GetType())
            .ToArray();

        Assert.Equal(
            [
                typeof(AggregateException),
                typeof(InvalidOperationException),
                typeof(IOException),
                typeof(AggregateException),
                typeof(ArgumentException)
            ],
            exceptionTypes);
    }

    [Fact]
    public void EnumerateExceptions_WhenUsingInnerExceptionChain_DoesNotExpandAggregateBranches()
    {
        var exception = new AggregateException(
            new InvalidOperationException("first", new IOException("first child")),
            new ArgumentException("second"));

        var messages = exception
            .EnumerateExceptions(ExceptionTraversalType.InnerExceptionChain)
            .Select(item => item.Message)
            .ToArray();

        Assert.Equal([exception.Message, "first", "first child"], messages);
    }

    [Fact]
    public void EnumerateExceptions_WhenTraversalTypeIsUnsupported_ThrowsArgumentOutOfRangeException()
    {
        var exceptions = new InvalidOperationException()
            .EnumerateExceptions((ExceptionTraversalType)(-1));

        Assert.Throws<ArgumentOutOfRangeException>(() => exceptions.ToArray());
    }

    [Fact]
    public void CanIgnoreException_WhenAggregateInnerMatchesBaseType_ReturnsTrue()
    {
        try
        {
            UnhandledExceptions.IgnoredExceptionList.Add(typeof(IOException));

            var aggregate = new AggregateException(new FileNotFoundException("missing"));
            var result = UnhandledExceptions.CanIgnoreException(aggregate);

            Assert.True(result);
        }
        finally
        {
            UnhandledExceptions.IgnoredExceptionList.Remove(typeof(IOException));
        }
    }

    [Fact]
    public void CanIgnoreException_WhenAggregateChildInnerExceptionMatches_ReturnsTrue()
    {
        try
        {
            UnhandledExceptions.IgnoredExceptionMessages.Add("nested match");
            var aggregate = new AggregateException(
                new InvalidOperationException("outer", new ArgumentException("nested match")));

            var result = UnhandledExceptions.CanIgnoreException(aggregate);

            Assert.True(result);
        }
        finally
        {
            UnhandledExceptions.IgnoredExceptionMessages.Remove("nested match");
        }
    }

    [Fact]
    public void CanIgnoreException_WhenNoMatch_ReturnsFalse()
    {
        var result = UnhandledExceptions.CanIgnoreException(new InvalidOperationException("unexpected"));
        Assert.False(result);
    }

    [Fact]
    public void CurrentDomainOnUnhandledException_WhenIgnored_RaisesExceptionThrownOnce()
    {
        var exception = new InvalidOperationException("ignored");
        var invocationCount = 0;
        EventHandler<StageKitExceptionEventArgs> handler = (_, _) => invocationCount++;

        try
        {
            UnhandledExceptions.IgnoredExceptionMessages.Add(exception.Message);
            UnhandledExceptions.ExceptionThrown += handler;

            UnhandledExceptions.CurrentDomainOnUnhandledException(
                null,
                new UnhandledExceptionEventArgs(exception, false));

            Assert.Equal(1, invocationCount);
        }
        finally
        {
            UnhandledExceptions.ExceptionThrown -= handler;
            UnhandledExceptions.IgnoredExceptionMessages.Remove(exception.Message);
        }
    }

    [Fact]
    public void CurrentDomainOnUnhandledException_WhenIgnoredAndTerminating_SavesBeforeExitEvent()
    {
        var exception = new InvalidOperationException("ignored terminating");
        var calls = new List<string>();
        var savable = new RecordingSavable(calls);
        EventHandler handler = (_, _) => calls.Add("exit");
        try
        {
            UnhandledExceptions.IgnoredExceptionMessages.Add(exception.Message);
            UnhandledExceptions.SettingsFilesToSaveBeforeCrash.Add(savable);
            UnhandledExceptions.BeforeForcedExit += handler;

            UnhandledExceptions.CurrentDomainOnUnhandledException(
                null, new UnhandledExceptionEventArgs(exception, true));

            Assert.Equal(["save", "exit"], calls);
        }
        finally
        {
            UnhandledExceptions.BeforeForcedExit -= handler;
            UnhandledExceptions.SettingsFilesToSaveBeforeCrash.Remove(savable);
            UnhandledExceptions.IgnoredExceptionMessages.Remove(exception.Message);
        }
    }

    [Fact]
    public void CurrentDomainOnUnhandledException_WhenSubscriberThrows_ContinuesInvokingSubscribers()
    {
        var invocationCount = 0;
        EventHandler<StageKitExceptionEventArgs> throwingHandler =
            (_, _) => throw new InvalidOperationException("subscriber failed");
        EventHandler<StageKitExceptionEventArgs> countingHandler = (_, _) => invocationCount++;

        try
        {
            UnhandledExceptions.ExceptionThrown += throwingHandler;
            UnhandledExceptions.ExceptionThrown += countingHandler;

            UnhandledExceptions.CurrentDomainOnUnhandledException(
                null,
                new UnhandledExceptionEventArgs(new InvalidOperationException("unhandled"), false));

            Assert.Equal(1, invocationCount);
        }
        finally
        {
            UnhandledExceptions.ExceptionThrown -= throwingHandler;
            UnhandledExceptions.ExceptionThrown -= countingHandler;
        }
    }

    [Fact]
    public void TaskSchedulerOnUnobservedTaskException_WhenIgnored_RaisesExceptionThrownOnce()
    {
        var exception = new AggregateException(new InvalidOperationException("ignored task"));
        var invocationCount = 0;
        EventHandler<StageKitExceptionEventArgs> handler = (_, _) => invocationCount++;

        try
        {
            UnhandledExceptions.IgnoredExceptionMessages.Add("ignored task");
            UnhandledExceptions.ExceptionThrown += handler;

            UnhandledExceptions.TaskSchedulerOnUnobservedTaskException(
                null,
                new UnobservedTaskExceptionEventArgs(exception));

            Assert.Equal(1, invocationCount);
        }
        finally
        {
            UnhandledExceptions.ExceptionThrown -= handler;
            UnhandledExceptions.IgnoredExceptionMessages.Remove("ignored task");
        }
    }

    [Fact]
    public void StageKitExceptionEventArgs_FromUnobservedTaskException_IsNonTerminating()
    {
        var eventArgs = new UnobservedTaskExceptionEventArgs(
            new AggregateException(new InvalidOperationException("unobserved")));

        var args = new StageKitExceptionEventArgs(eventArgs);

        Assert.False(args.IsTerminating);
    }

    [Fact]
    public void TaskSchedulerOnUnobservedTaskException_WhenNotIgnored_ReturnsWithoutTerminating()
    {
        var invocationCount = 0;
        EventHandler<StageKitExceptionEventArgs> handler = (_, _) => invocationCount++;
        var eventArgs = new UnobservedTaskExceptionEventArgs(
            new AggregateException(new InvalidOperationException("unobserved")));

        try
        {
            UnhandledExceptions.ExceptionThrown += handler;

            UnhandledExceptions.TaskSchedulerOnUnobservedTaskException(null, eventArgs);

            Assert.Equal(1, invocationCount);
        }
        finally
        {
            UnhandledExceptions.ExceptionThrown -= handler;
        }
    }

    [Fact]
    public void TaskSchedulerOnUnobservedTaskException_WhenConfiguredTerminating_ExposesTerminatingFlag()
    {
        var originalConfiguration = UnhandledExceptions.UnobservedTaskExceptionIsTerminating;
        var exception = new AggregateException(new InvalidOperationException("configured terminating"));
        StageKitExceptionEventArgs? receivedArgs = null;
        EventHandler<StageKitExceptionEventArgs> handler = (_, args) => receivedArgs = args;

        try
        {
            UnhandledExceptions.UnobservedTaskExceptionIsTerminating = true;
            UnhandledExceptions.IgnoredExceptionMessages.Add(exception.InnerException!.Message);
            UnhandledExceptions.ExceptionThrown += handler;

            UnhandledExceptions.TaskSchedulerOnUnobservedTaskException(
                null,
                new UnobservedTaskExceptionEventArgs(exception));

            Assert.NotNull(receivedArgs);
            Assert.True(receivedArgs.IsTerminating);
        }
        finally
        {
            UnhandledExceptions.ExceptionThrown -= handler;
            UnhandledExceptions.IgnoredExceptionMessages.Remove(exception.InnerException!.Message);
            UnhandledExceptions.UnobservedTaskExceptionIsTerminating = originalConfiguration;
        }
    }

    [Fact]
    public void HandleUnhandledException_WhenIgnored_RaisesExceptionThrownWithIgnoredFlag()
    {
        var exception = new InvalidOperationException("direct ignored");
        StageKitExceptionEventArgs? receivedArgs = null;
        EventHandler<StageKitExceptionEventArgs> handler = (_, args) => receivedArgs = args;

        try
        {
            UnhandledExceptions.IgnoredExceptionMessages.Add(exception.Message);
            UnhandledExceptions.ExceptionThrown += handler;

            UnhandledExceptions.HandleUnhandledException(exception);

            Assert.NotNull(receivedArgs);
            Assert.True(receivedArgs.IsIgnored);
        }
        finally
        {
            UnhandledExceptions.ExceptionThrown -= handler;
            UnhandledExceptions.IgnoredExceptionMessages.Remove(exception.Message);
        }
    }

    [Fact]
    public void HandleUnhandledException_WhenEventArgsAreIgnored_DoesNotForceExit()
    {
        var invocationCount = 0;
        EventHandler<StageKitExceptionEventArgs> handler = (_, _) => invocationCount++;

        try
        {
            UnhandledExceptions.ExceptionThrown += handler;
            var args = new StageKitExceptionEventArgs(new InvalidOperationException("ignored"), false)
            {
                IsIgnored = true
            };

            UnhandledExceptions.HandleUnhandledException(args, false);

            Assert.Equal(1, invocationCount);
        }
        finally
        {
            UnhandledExceptions.ExceptionThrown -= handler;
        }
    }
}
