using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Dfs.Client.Desktop.ViewModels;
using Xunit;

namespace Dfs.Tests.Client;

public class AsyncRelayCommandTests
{
    [Fact]
    public async Task CanExecute_WhileExecutionIsPending_ReturnsFalse()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = new AsyncRelayCommand(() => tcs.Task);

        Assert.True(command.CanExecute(null));

        var execution = command.ExecuteAsync();

        Assert.False(command.CanExecute(null));

        tcs.SetResult();
        await execution;

        Assert.True(command.CanExecute(null));
    }

    [Fact]
    public async Task ExecuteAsync_WhileExecutionIsPending_DoesNotInvokeDelegateAgain()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocations = 0;
        var command = new AsyncRelayCommand(() =>
        {
            invocations++;
            return tcs.Task;
        });

        var first = command.ExecuteAsync();
        var second = command.ExecuteAsync();

        Assert.Equal(1, invocations);
        Assert.True(second.IsCompleted);

        tcs.SetResult();
        await first;

        Assert.Equal(1, invocations);
    }

    [Fact]
    public async Task CanExecuteChanged_RaisedWhenExecutionStartsAndFinishes()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = new AsyncRelayCommand(() => tcs.Task);
        var canExecuteStatesAtEvent = new List<bool>();
        command.CanExecuteChanged += (_, _) => canExecuteStatesAtEvent.Add(command.CanExecute(null));

        var execution = command.ExecuteAsync();

        Assert.Single(canExecuteStatesAtEvent);
        Assert.False(canExecuteStatesAtEvent[0]);

        tcs.SetResult();
        await execution;

        Assert.Equal(2, canExecuteStatesAtEvent.Count);
        Assert.True(canExecuteStatesAtEvent[1]);
    }

    [Fact]
    public async Task Execute_WhenDelegateThrowsSynchronously_SetsFaultedLastExecutionAndPropagatesException()
    {
        var command = new AsyncRelayCommand(() => throw new InvalidOperationException("boom"));

        command.Execute(null);

        Assert.True(command.LastExecution.IsFaulted);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => command.LastExecution);
        Assert.Equal("boom", ex.Message);
        Assert.True(command.CanExecute(null));
    }

    [Fact]
    public async Task ExecuteAsync_AfterCompletion_CanExecuteAgain()
    {
        var invocations = 0;
        TaskCompletionSource? currentTcs = null;
        var command = new AsyncRelayCommand(() =>
        {
            invocations++;
            currentTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return currentTcs.Task;
        });

        var first = command.ExecuteAsync();
        Assert.NotNull(currentTcs);
        currentTcs.SetResult();
        await first;

        var second = command.ExecuteAsync();
        Assert.NotNull(currentTcs);
        currentTcs.SetResult();
        await second;

        Assert.Equal(2, invocations);
        Assert.True(command.CanExecute(null));
    }
}
