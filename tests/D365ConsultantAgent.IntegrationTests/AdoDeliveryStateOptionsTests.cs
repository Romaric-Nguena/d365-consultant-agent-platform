using System.Text.Json;
using D365ConsultantAgent.AdminApi;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Le réglage « état du ticket à la livraison » était un champ libre : sur le ticket 171,
/// « Resolved » (un état Agile) a été saisi pour un projet en process Basic, et la mise à jour du
/// ticket a été rejetée en 400 au moment de livrer. La console ne propose donc plus que des états
/// que le process accepte — ces tests couvrent la lecture de la réponse Azure DevOps et le calcul
/// de cette liste.
/// </summary>
public class AdoDeliveryStateOptionsTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static IReadOnlyList<string> CommonOf(string workItemTypesJson) =>
        AdminApiFactory.CommonWorkItemStates(
            AdminApiFactory.ParseWorkItemTypeStates(Parse(workItemTypesJson)).Select(t => t.States));

    [Fact]
    public void A_basic_process_offers_its_three_states_in_process_order()
    {
        var response = """
            {"value":[
              {"name":"Issue","states":[{"name":"To Do"},{"name":"Doing"},{"name":"Done"}]},
              {"name":"Task","states":[{"name":"To Do"},{"name":"Doing"},{"name":"Done"}]},
              {"name":"Epic","states":[{"name":"To Do"},{"name":"Doing"},{"name":"Done"}]}]}
            """;

        // Process order, not alphabetical: "To Do → Doing → Done" is how the team reads its board.
        CommonOf(response).Should().Equal("To Do", "Doing", "Done");
    }

    [Fact]
    public void A_state_that_only_some_types_accept_is_not_offered()
    {
        // Agile: 'Resolved' exists on User Story and Bug but not on Task. Offering it would set up
        // exactly the failure of WI 171 for any ticket of the wrong type.
        var response = """
            {"value":[
              {"name":"User Story","states":[{"name":"New"},{"name":"Active"},{"name":"Resolved"},{"name":"Closed"}]},
              {"name":"Task","states":[{"name":"New"},{"name":"Active"},{"name":"Closed"}]},
              {"name":"Bug","states":[{"name":"New"},{"name":"Active"},{"name":"Resolved"},{"name":"Closed"}]}]}
            """;

        var states = CommonOf(response);

        states.Should().Equal("New", "Active", "Closed");
        states.Should().NotContain("Resolved", "a Task would refuse it, and the setting applies to every ticket");
    }

    [Fact]
    public void Types_are_still_listed_when_the_response_carries_no_states()
    {
        // The real cause of the empty dropdown on 27/07: the work item type list does not always
        // carry states. The names must still come back so the caller can fetch each type's states
        // from the dedicated endpoint — returning nothing here is what silently fell back to a
        // free-text field.
        var types = AdminApiFactory.ParseWorkItemTypeStates(Parse("""
            {"value":[{"name":"Issue"},{"name":"Task"},{"name":"Epic"}]}
            """));

        types.Select(t => t.Name).Should().Equal("Issue", "Task", "Epic");
        types.Should().OnlyContain(t => t.States.Count == 0, "states are fetched separately");
    }

    [Fact]
    public void A_disabled_type_does_not_narrow_the_offered_states()
    {
        // A disabled type carries no ticket, so letting its states constrain the intersection would
        // shrink the list for no reason.
        var response = """
            {"value":[
              {"name":"Issue","states":[{"name":"To Do"},{"name":"Doing"},{"name":"Done"}]},
              {"name":"Legacy","isDisabled":true,"states":[{"name":"Frozen"}]}]}
            """;

        CommonOf(response).Should().Equal("To Do", "Doing", "Done");
    }

    [Fact]
    public void A_type_whose_states_could_not_be_read_is_ignored_rather_than_emptying_the_list()
    {
        // One unreadable type must not send the operator back to typing state names by hand.
        AdminApiFactory.CommonWorkItemStates([["To Do", "Doing", "Done"], []])
            .Should().Equal("To Do", "Doing", "Done");
    }

    [Fact]
    public void System_types_are_identified_so_they_cannot_empty_the_list()
    {
        // The actual cause of the empty dropdown, confirmed live on 27/07: every project ships
        // system types (code review, feedback, test) whose states are unrelated to a ticket's.
        // Intersecting over them guaranteed an empty result on ANY project, whatever the process.
        var categories = Parse("""
            {"value":[
              {"name":"Issue Category","referenceName":"Microsoft.RequirementCategory",
               "workItemTypes":[{"name":"Issue"}]},
              {"name":"Hidden Types Category","referenceName":"Microsoft.HiddenCategory",
               "workItemTypes":[{"name":"Code Review Request"},{"name":"Test Case"},{"name":"Shared Steps"}]}]}
            """);

        var hidden = AdminApiFactory.HiddenWorkItemTypeNames(categories);

        hidden.Should().BeEquivalentTo("Code Review Request", "Test Case", "Shared Steps");
        hidden.Should().NotContain("Issue", "a real ticket type must keep constraining the list");
    }

    [Fact]
    public void A_basic_project_keeps_its_states_once_system_types_are_removed()
    {
        // End to end on the shape Azure DevOps really returns for a Basic project.
        var hidden = AdminApiFactory.HiddenWorkItemTypeNames(Parse("""
            {"value":[{"referenceName":"Microsoft.HiddenCategory",
                       "workItemTypes":[{"name":"Code Review Request"},{"name":"Test Case"}]}]}
            """));

        var types = AdminApiFactory.ParseWorkItemTypeStates(Parse("""
            {"value":[
              {"name":"Epic","states":[{"name":"To Do"},{"name":"Doing"},{"name":"Done"}]},
              {"name":"Issue","states":[{"name":"To Do"},{"name":"Doing"},{"name":"Done"}]},
              {"name":"Task","states":[{"name":"To Do"},{"name":"Doing"},{"name":"Done"}]},
              {"name":"Code Review Request","states":[{"name":"Requested"},{"name":"Closed"}]},
              {"name":"Test Case","states":[{"name":"Design"},{"name":"Ready"},{"name":"Closed"}]}]}
            """));

        var states = AdminApiFactory.CommonWorkItemStates(
            types.Where(t => !hidden.Contains(t.Name)).Select(t => t.States));

        states.Should().Equal("To Do", "Doing", "Done");
    }

    [Fact]
    public void Unreadable_categories_leave_every_type_in_place()
    {
        // Better an empty list the console explains than types excluded on a guess.
        AdminApiFactory.HiddenWorkItemTypeNames(Parse("""{"count":0}""")).Should().BeEmpty();
        AdminApiFactory.HiddenWorkItemTypeNames(Parse("""{"value":[{"referenceName":"Microsoft.TaskCategory"}]}"""))
            .Should().BeEmpty();
    }

    [Fact]
    public void A_response_without_usable_types_yields_nothing_rather_than_a_wrong_list()
    {
        AdminApiFactory.ParseWorkItemTypeStates(Parse("""{"value":[]}""")).Should().BeEmpty();
        AdminApiFactory.ParseWorkItemTypeStates(Parse("""{"count":0}""")).Should().BeEmpty();
        AdminApiFactory.CommonWorkItemStates([]).Should().BeEmpty();
    }
}
