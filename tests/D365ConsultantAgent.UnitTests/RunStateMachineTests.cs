using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class RunStateMachineTests
{
    [Theory]
    [InlineData(RunState.Analysis, RunState.AwaitingG1)]
    [InlineData(RunState.Analysis, RunState.Escalated)]
    [InlineData(RunState.AwaitingG1, RunState.Implementation)]
    [InlineData(RunState.AwaitingG1, RunState.Analysis)] // plan rejected at G1 → back to analysis
    [InlineData(RunState.Implementation, RunState.Quality)]
    [InlineData(RunState.Quality, RunState.AwaitingG2)]
    [InlineData(RunState.Quality, RunState.Implementation)] // remediation loop
    [InlineData(RunState.AwaitingG2, RunState.Closed)]
    [InlineData(RunState.AwaitingG2, RunState.Implementation)] // rework requested at G2
    [InlineData(RunState.AwaitingG2, RunState.Escalated)]
    public void Legal_transitions_are_allowed(RunState from, RunState to)
    {
        RunStateMachine.CanTransition(from, to).Should().BeTrue();

        var act = () => RunStateMachine.EnsureTransition(from, to);
        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(RunState.Analysis, RunState.Implementation)] // G1 cannot be skipped
    [InlineData(RunState.Analysis, RunState.Closed)]
    [InlineData(RunState.AwaitingG1, RunState.Quality)]
    [InlineData(RunState.Implementation, RunState.AwaitingG2)] // quality cannot be skipped
    [InlineData(RunState.Implementation, RunState.Closed)]
    [InlineData(RunState.Quality, RunState.Closed)] // G2 cannot be skipped
    [InlineData(RunState.Closed, RunState.Analysis)] // terminal
    [InlineData(RunState.Closed, RunState.Closed)]
    [InlineData(RunState.Escalated, RunState.Implementation)] // terminal
    [InlineData(RunState.AwaitingG2, RunState.Analysis)]
    public void Illegal_transitions_are_refused(RunState from, RunState to)
    {
        RunStateMachine.CanTransition(from, to).Should().BeFalse();

        var act = () => RunStateMachine.EnsureTransition(from, to);
        act.Should().Throw<InvalidRunStateTransitionException>()
            .Which.Message.Should().Contain(from.ToString()).And.Contain(to.ToString());
    }

    [Theory]
    [InlineData(RunState.Closed, true)]
    [InlineData(RunState.Escalated, true)]
    [InlineData(RunState.Analysis, false)]
    [InlineData(RunState.AwaitingG1, false)]
    [InlineData(RunState.Implementation, false)]
    [InlineData(RunState.Quality, false)]
    [InlineData(RunState.AwaitingG2, false)]
    public void Terminal_states_are_identified(RunState state, bool expected)
    {
        RunStateMachine.IsTerminal(state).Should().Be(expected);
    }
}
