using CVPN.Core;

namespace CVPN.Tests;

public class AsyncRelayCommandTests
{
    [Fact]
    public async Task Second_run_is_blocked_while_first_is_running()
    {
        var gate = new TaskCompletionSource();
        var runs = 0;
        var command = new AsyncRelayCommand(async () =>
        {
            runs++;
            await gate.Task;
        });

        var first = command.ExecuteAsync();
        Assert.True(command.IsRunning);
        Assert.False(command.CanExecute(null));

        command.Execute(null);
        Assert.Equal(1, runs);

        gate.SetResult();
        await first;

        Assert.False(command.IsRunning);
        Assert.True(command.CanExecute(null));
    }

    [Fact]
    public void Concurrent_command_stays_available_while_running()
    {
        var gate = new TaskCompletionSource();
        var command = new AsyncRelayCommand(() => gate.Task, allowConcurrent: true);

        command.Execute(null);

        Assert.True(command.IsRunning);
        Assert.True(command.CanExecute(null));
        gate.SetResult();
    }

    [Fact]
    public void Predicate_is_respected()
    {
        var allowed = false;
        var command = new AsyncRelayCommand(() => Task.CompletedTask, () => allowed);

        Assert.False(command.CanExecute(null));
        allowed = true;
        Assert.True(command.CanExecute(null));
    }

    [Fact]
    public async Task Running_flag_is_cleared_after_failure()
    {
        var command = new AsyncRelayCommand(() => throw new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(command.ExecuteAsync);

        Assert.False(command.IsRunning);
    }
}
