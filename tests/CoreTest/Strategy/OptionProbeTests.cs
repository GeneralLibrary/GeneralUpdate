using System.Collections.Concurrent;
using System.Reflection;
using GeneralUpdate.Core;
using GeneralUpdate.Core.Configuration;

namespace CoreTest.Strategy;

public class OptionProbeTests
{
    [Fact]
    public void SetOption_false_is_stored_and_read_back()
    {
        var bootstrap = new GeneralUpdateBootstrap();
        bootstrap.SetOption(Option.LaunchClientAfterUpdate, false);

        var field = typeof(AbstractBootstrap<GeneralUpdateBootstrap, GeneralUpdate.Core.Strategy.IStrategy>)
            .GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        var options = (ConcurrentDictionary<Option, OptionValue>)field!.GetValue(bootstrap)!;
        var stored = options.TryGetValue(Option.LaunchClientAfterUpdate, out var value);
        Assert.True(stored, "The option was not stored.");
        Assert.False((bool)value!.GetValue());

        var getMethod = typeof(AbstractBootstrap<GeneralUpdateBootstrap, GeneralUpdate.Core.Strategy.IStrategy>)
            .GetMethod("GetOption", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.MakeGenericMethod(typeof(bool));
        Assert.NotNull(getMethod);
        var readBack = (bool)getMethod!.Invoke(bootstrap, new object[] { Option.LaunchClientAfterUpdate })!;
        Assert.False(readBack);
    }
}
