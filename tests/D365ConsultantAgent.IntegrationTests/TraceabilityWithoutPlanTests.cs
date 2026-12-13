using System.Text.Json;
using D365ConsultantAgent.Mcp;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #57 — tracer n'est pas modifier.
///
/// <para><b>Le mur.</b> Le 30/07/2026, deux runs l'ont heurté par des côtés opposés. T6 est un
/// ticket d'<b>analyse</b> dont le livrable EST un rapport : il ne pouvait pas le publier, parce
/// que <c>update_work_item</c> exige un plan approuvé et qu'un run qui n'écrit rien n'en a pas.
/// T7 a été <b>escaladé</b> pour injection : l'escalade étant terminale, le ticket ne portait
/// aucune trace de ce qui s'était passé — précisément le cas où il faut prévenir quelqu'un.</para>
///
/// <para><b>Le piège évité.</b> Le tool substitue l'état de livraison de l'instance quand aucun
/// n'est demandé. Un prédicat qui n'aurait regardé que <c>state</c> aurait donc laissé passer un
/// appel changeant l'état du ticket <i>par le défaut</i>, gate contournée. L'absence de
/// <c>planHash</c> fait partie de la condition pour cette raison, et ces tests la figent.</para>
/// </summary>
public class TraceabilityWithoutPlanTests
{
    private static IDictionary<string, JsonElement> Args(params (string Key, object? Value)[] paires)
    {
        var json = JsonSerializer.SerializeToElement(
            paires.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value!));
        return json.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
    }

    private static bool Passe(string tool, IDictionary<string, JsonElement> arguments) =>
        WriteToolGate.IsTraceabilityOnlyForTests(tool, arguments);

    [Fact]
    public void A_bare_comment_may_be_posted_without_any_plan()
    {
        Passe("update_work_item", Args(("runId", "r"), ("comment", "Analyse T6 : cartographie livrée.")))
            .Should().BeTrue("un run qui n'ecrit rien doit pouvoir rendre son rapport");
    }

    [Fact]
    public void Asking_for_a_state_puts_the_call_back_behind_the_gate()
    {
        Passe("update_work_item", Args(("runId", "r"), ("comment", "c"), ("state", "Done")))
            .Should().BeFalse("changer l'etat du ticket est une modification, pas une trace");
    }

    [Fact]
    public void Linking_a_pull_request_puts_the_call_back_behind_the_gate()
    {
        Passe("update_work_item", Args(("runId", "r"), ("comment", "c"), ("pullRequestId", 24)))
            .Should().BeFalse();
    }

    [Fact]
    public void Carrying_a_plan_hash_always_goes_through_the_gate()
    {
        // Le piege : sans cette clause, un appel « sans etat » mais AVEC un hash aurait saute la
        // verification, puis se serait vu appliquer l'etat par defaut de l'instance.
        Passe("update_work_item", Args(("runId", "r"), ("planHash", "abc"), ("comment", "c")))
            .Should().BeFalse("un hash presente doit etre verifie, jamais contourne");
    }

    [Fact]
    public void The_exception_is_for_this_tool_alone()
    {
        Passe("create_column", Args(("runId", "r"), ("comment", "c")))
            .Should().BeFalse("aucun autre tool d'ecriture ne beneficie de cette porte");
    }
}
