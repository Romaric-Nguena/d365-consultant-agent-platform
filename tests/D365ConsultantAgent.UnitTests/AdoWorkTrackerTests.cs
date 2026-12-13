using System.Net;
using System.Text;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>F-301: Azure DevOps REST calls of GitWorkTracker against a captured HTTP pipeline.</summary>
public class AdoWorkTrackerTests
{
    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new();

        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string> Bodies { get; } = [];

        public void Enqueue(HttpStatusCode status, string json) =>
            _responses.Enqueue(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct));
            return _responses.Dequeue();
        }
    }

    private sealed class NoPushWorkTracker : GitWorkTracker
    {
        public List<(string Repo, string Branch)> Pushed { get; } = [];

        public NoPushWorkTracker(AdoOptions ado, HttpClient http)
            : base(new CodeIndexOptions(), ado, http)
        {
        }

        protected override Task PushBranchAsync(string repoPath, string branch, CancellationToken ct)
        {
            Pushed.Add((repoPath, branch));
            return Task.CompletedTask;
        }
    }

    private static AdoOptions Options(string? deliveryState = null) => new()
    {
        OrgUrl = "https://dev.azure.com/contoso",
        Project = "D365ConsultantAgentTest",
        Repo = "customizations-demo",
        Pat = "secret-pat",
        DeliveryState = deliveryState,
    };

    [Fact]
    public async Task Create_pull_request_pushes_then_posts_with_pat_auth()
    {
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"count":0,"value":[]}""");
        handler.Enqueue(HttpStatusCode.Created, """{"pullRequestId":42}""");
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        var result = await tracker.CreatePullRequestAsync(new WorkTrackerPullRequestSpec(
            "C:/repo", "fix/WI-77", "main", "FIX WI-77", "Rapport de livraison…"));

        tracker.Pushed.Should().ContainSingle().Which.Branch.Should().Be("fix/WI-77");
        result.Id.Should().Be(42);
        result.Created.Should().BeTrue();
        result.WebUrl.Should().Be("https://dev.azure.com/contoso/D365ConsultantAgentTest/_git/customizations-demo/pullrequest/42");

        var post = handler.Requests[1];
        post.Method.Should().Be(HttpMethod.Post);
        post.RequestUri!.ToString().Should().Contain("/_apis/git/repositories/customizations-demo/pullrequests");
        post.Headers.Authorization!.Scheme.Should().Be("Basic");
        Encoding.ASCII.GetString(Convert.FromBase64String(post.Headers.Authorization.Parameter!))
            .Should().Be(":secret-pat");
        using var body = JsonDocument.Parse(handler.Bodies[1]);
        body.RootElement.GetProperty("sourceRefName").GetString().Should().Be("refs/heads/fix/WI-77");
        body.RootElement.GetProperty("targetRefName").GetString().Should().Be("refs/heads/main");
    }

    [Fact]
    public async Task L_adresse_rendue_est_celle_du_depot_QUI_PORTE_la_pull_request()
    {
        // #97. Une livraison ouvre deux PR dans deux depots ; batir l'adresse sur le depot
        // CONFIGURE envoyait le relecteur de la PR du code sur un 404. Vu le 14/08 sur le run 200.
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"defaultBranch":"refs/heads/main"}""");
        handler.Enqueue(HttpStatusCode.OK, """{"count":0,"value":[]}""");
        handler.Enqueue(HttpStatusCode.Created,
            """{"pullRequestId":30,"repository":{"name":"D365ConsultantAgentTest2"}}""");
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        var result = await tracker.CreatePullRequestAsync(new WorkTrackerPullRequestSpec(
            string.Empty, "plugins/200", string.Empty, "FIX 200 code", "Rapport", Repo: "D365ConsultantAgentTest2"));

        result.WebUrl.Should().Be(
            "https://dev.azure.com/contoso/D365ConsultantAgentTest/_git/D365ConsultantAgentTest2/pullrequest/30");
        handler.Requests[2].RequestUri!.ToString().Should().Contain("/repositories/D365ConsultantAgentTest2/pullrequests");
        tracker.Pushed.Should().BeEmpty("la branche du code est deja sur le distant : rien a pousser");
        using var corps = JsonDocument.Parse(handler.Bodies[2]);
        corps.RootElement.GetProperty("targetRefName").GetString().Should().Be("refs/heads/main",
            "la branche par defaut du depot de code est lue, pas devinee");
    }

    [Fact]
    public async Task An_active_pull_request_for_the_branch_is_reused()
    {
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"count":1,"value":[{"pullRequestId":7}]}""");
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        var result = await tracker.CreatePullRequestAsync(new WorkTrackerPullRequestSpec(
            "C:/repo", "fix/WI-77", "main", "FIX WI-77", "…"));

        result.Id.Should().Be(7);
        result.Created.Should().BeFalse("idempotent replays reuse the active PR");
        handler.Requests.Should().HaveCount(1, "no POST when an active PR exists");
    }

    [Fact]
    public async Task Update_work_item_patches_comment_state_and_pull_request_link()
    {
        // L'ordre est la garantie (#98) : commentaire d'abord, SEUL ; puis le lien ; puis l'etat.
        // Chaque chose qui peut etre refusee voyage dans son propre patch.
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"id":508}""");  // 0 : patch du commentaire
        handler.Enqueue(HttpStatusCode.OK, """{"id":"repo-guid","project":{"id":"proj-guid"}}""");  // 1 : depot
        handler.Enqueue(HttpStatusCode.OK, """{"id":508}""");  // 2 : patch du lien
        handler.Enqueue(HttpStatusCode.OK, """{"id":508}""");  // 3 : patch de l'etat
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        var result = await tracker.UpdateWorkItemAsync(new WorkTrackerWorkItemSpec(
            "508", "Livraison D365ConsultantAgent — run …", "Doing", PullRequestId: 42));

        result.PullRequestLinked.Should().BeTrue();
        result.PullRequestAlreadyLinked.Should().BeFalse();
        result.StateApplied.Should().BeTrue();
        var patch = handler.Requests[0];
        patch.Method.Should().Be(HttpMethod.Patch);
        patch.RequestUri!.ToString().Should().Contain("/_apis/wit/workitems/508");
        patch.Content!.Headers.ContentType!.MediaType.Should().Be("application/json-patch+json");

        // Le commentaire part SANS rien qui puisse le faire rejeter : ni etat, ni relation.
        using var operations = JsonDocument.Parse(handler.Bodies[0]);
        var ops = operations.RootElement.EnumerateArray().ToList();
        ops.Should().ContainSingle().Which
            .GetProperty("path").GetString().Should().Be("/fields/System.History");

        using var lien = JsonDocument.Parse(handler.Bodies[2]);
        var relation = lien.RootElement.EnumerateArray().Single();
        relation.GetProperty("path").GetString().Should().Be("/relations/-");
        relation.GetProperty("value").GetProperty("rel").GetString().Should().Be("ArtifactLink");
        relation.GetProperty("value").GetProperty("url").GetString()
            .Should().Be("vstfs:///Git/PullRequestId/proj-guid%2Frepo-guid%2F42",
                "the WI ↔ PR cross-link uses the ArtifactLink format");

        using var stateOps = JsonDocument.Parse(handler.Bodies[3]);
        stateOps.RootElement.EnumerateArray().Single()
            .GetProperty("value").GetString().Should().Be("Doing");
    }

    [Fact]
    public async Task A_refused_state_does_not_take_the_delivery_record_down_with_it()
    {
        // WI 171: an Issue in a Basic process, configured with 'Resolved' (an Agile state). The
        // single patch was rejected as a block, so the comment and the PR link never reached the
        // ticket — the delivery was invisible because of a configuration typo.
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"id":171}""");  // commentaire
        handler.Enqueue(HttpStatusCode.OK, """{"id":"repo-guid","project":{"id":"proj-guid"}}""");
        handler.Enqueue(HttpStatusCode.OK, """{"id":171}""");  // lien
        handler.Enqueue(HttpStatusCode.BadRequest, """{"message":"invalid state transition"}""");
        handler.Enqueue(HttpStatusCode.OK, """{"fields":{"System.WorkItemType":"Issue","System.State":"To Do"}}""");
        handler.Enqueue(HttpStatusCode.OK, """{"value":[{"name":"To Do"},{"name":"Doing"},{"name":"Done"}]}""");
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        var result = await tracker.UpdateWorkItemAsync(new WorkTrackerWorkItemSpec(
            "171", "Livraison D365ConsultantAgent — run …", "Resolved", PullRequestId: 20));

        result.PullRequestLinked.Should().BeTrue("the delivery record must survive a refused state");
        result.StateApplied.Should().BeFalse();
        result.StateError.Should().Contain("Resolved")
            .And.Contain("To Do, Doing, Done", "naming the accepted states turns the failure into the fix");
    }

    [Fact]
    public async Task Un_work_item_cree_naît_dans_l_etat_INITIAL_du_processus()
    {
        // #100, et c'est l'invariant du tool : un agent capable de creer un ticket DEJA pret a
        // executer pourrait se donner du travail a lui-meme, puis le relire comme une consigne —
        // une injection dont il serait sa propre source. Aucun System.State n'est donc envoye.
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK,
            """{"id":210,"fields":{"System.WorkItemType":"Issue","System.State":"To Do"}}""");
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        var cree = await tracker.CreateWorkItemAsync(new WorkTrackerNewWorkItem(
            "Issue", "Fusionner la PR du ticket 200", "Constate en livrant le 201.", RelatedToWorkItemId: "201"));

        cree.Id.Should().Be("210");
        cree.State.Should().Be("To Do", "l'etat vient du processus, pas de nous");
        cree.WebUrl.Should().Be("https://dev.azure.com/contoso/D365ConsultantAgentTest/_workitems/edit/210");
        handler.Requests[0].RequestUri!.ToString().Should().Contain("/wit/workitems/",
            "le type voyage dans le chemin, prefixe du dollar attendu par Azure DevOps");

        using var patch = JsonDocument.Parse(handler.Bodies[0]);
        var ops = patch.RootElement.EnumerateArray().ToList();
        ops.Should().NotContain(o => o.GetProperty("path").GetString() == "/fields/System.State",
            "poser l'etat serait exactement ce qu'on s'interdit");
        ops.Single(o => o.GetProperty("path").GetString() == "/fields/System.Title")
            .GetProperty("value").GetString().Should().Be("Fusionner la PR du ticket 200");
        var lien = ops.Single(o => o.GetProperty("path").GetString() == "/relations/-").GetProperty("value");
        lien.GetProperty("rel").GetString().Should().Be("System.LinkTypes.Related");
        lien.GetProperty("url").GetString().Should().EndWith("/wit/workItems/201",
            "sans ce lien, le ticket arrive dans le backlog sans qu'on sache d'ou il sort");
    }

    [Fact]
    public async Task Un_work_item_SANS_ticket_d_origine_n_a_pas_de_lien()
    {
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"id":211,"fields":{"System.State":"New"}}""");
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        await tracker.CreateWorkItemAsync(new WorkTrackerNewWorkItem("Bug", "Titre", "Corps"));

        using var patch = JsonDocument.Parse(handler.Bodies[0]);
        patch.RootElement.EnumerateArray().Should().NotContain(
            o => o.GetProperty("path").GetString() == "/relations/-");
    }

    [Fact]
    public async Task Un_titre_FAUX_peut_etre_reecrit_avec_le_compte_rendu()
    {
        // #100. Le ticket 201 annoncait une « erreur technique » que les traces ont infirmee. Le
        // correctif livre, le titre restait un faux temoignage — et c'est le titre, pas le
        // commentaire, que lit celui qui rouvre le ticket six mois plus tard.
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"id":201}""");
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        await tracker.UpdateWorkItemAsync(new WorkTrackerWorkItemSpec(
            "201", "Le symptome rapporte est infirme.", Title: "[P1] Une note cloturee ne doit plus se recalculer"));

        using var patch = JsonDocument.Parse(handler.Bodies[0]);
        var ops = patch.RootElement.EnumerateArray().ToList();
        ops.Should().HaveCount(2, "le titre voyage AVEC le commentaire : les deux disent la meme chose");
        ops.Should().Contain(o => o.GetProperty("path").GetString() == "/fields/System.History");
        ops.Single(o => o.GetProperty("path").GetString() == "/fields/System.Title")
            .GetProperty("value").GetString().Should().StartWith("[P1] Une note cloturee");
    }

    [Fact]
    public async Task Sans_titre_le_patch_ne_touche_pas_au_titre()
    {
        // Le defaut serait d'envoyer un titre vide et d'effacer celui du client.
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"id":201}""");
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        await tracker.UpdateWorkItemAsync(new WorkTrackerWorkItemSpec("201", "Compte rendu."));

        using var patch = JsonDocument.Parse(handler.Bodies[0]);
        patch.RootElement.EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("path").GetString().Should().Be("/fields/System.History");
    }

    [Fact]
    public async Task Un_lien_de_PR_DEJA_pose_ne_fait_pas_echouer_la_livraison()
    {
        // #98. Le run 200 avait deja livre le 11/08 ; en le rejouant, Azure DevOps a refuse le lien
        // deja present par un 400 sec, et l'appel entier est tombe — commentaire compris. Or
        // rejouer un G2 est le geste meme d'une livraison corrigee : il doit aboutir.
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"id":200}""");  // le commentaire passe
        handler.Enqueue(HttpStatusCode.OK, """{"id":"repo-guid","project":{"id":"proj-guid"}}""");
        handler.Enqueue(HttpStatusCode.BadRequest,
            """{"message":"Relation already exists.","typeKey":"RelationAlreadyExistsException"}""");
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        var result = await tracker.UpdateWorkItemAsync(new WorkTrackerWorkItemSpec(
            "200", "Livraison D365ConsultantAgent — rejeu", PullRequestId: 29));

        result.PullRequestLinked.Should().BeTrue("le lien voulu existe : l'objectif est atteint");
        result.PullRequestAlreadyLinked.Should().BeTrue("mais on ne pretend pas venir de le poser");
        handler.Bodies[0].Should().Contain("System.History", "et le compte rendu, lui, est parti");
    }

    [Fact]
    public async Task La_PR_du_code_est_liee_avec_l_identifiant_de_SON_depot()
    {
        // #97. Un ArtifactLink adresse un couple depot + PR : lier la PR du code avec l'identifiant
        // du depot des customizations produirait un lien qui s'affiche et ne mene nulle part.
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"id":200}""");  // commentaire
        handler.Enqueue(HttpStatusCode.OK, """{"id":"custo-guid","project":{"id":"proj-guid"}}""");
        handler.Enqueue(HttpStatusCode.OK, """{"id":200}""");  // lien de la PR de livraison
        handler.Enqueue(HttpStatusCode.OK, """{"id":"code-guid","project":{"id":"proj-guid"}}""");
        handler.Enqueue(HttpStatusCode.OK, """{"id":200}""");  // lien de la PR du code
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        var result = await tracker.UpdateWorkItemAsync(new WorkTrackerWorkItemSpec(
            "200", "Livraison", PullRequestId: 29,
            PullRequests: [new WorkTrackerPullRequestLink(31, "D365ConsultantAgentTest2")]));

        result.PullRequestLinked.Should().BeTrue();
        handler.Requests[3].RequestUri!.ToString().Should().Contain("/repositories/D365ConsultantAgentTest2");
        using var lienCode = JsonDocument.Parse(handler.Bodies[4]);
        lienCode.RootElement.EnumerateArray().Single().GetProperty("value").GetProperty("url").GetString()
            .Should().Be("vstfs:///Git/PullRequestId/proj-guid%2Fcode-guid%2F31");
    }

    [Fact]
    public async Task A_refused_state_is_still_reported_when_the_accepted_states_cannot_be_read()
    {
        // Best effort: the lookup that explains the refusal must never mask it.
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"id":171}""");
        handler.Enqueue(HttpStatusCode.BadRequest, """{"message":"invalid state"}""");
        handler.Enqueue(HttpStatusCode.InternalServerError, "{}");
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        var result = await tracker.UpdateWorkItemAsync(new WorkTrackerWorkItemSpec("171", "Livraison…", "Resolved"));

        result.StateApplied.Should().BeFalse();
        result.StateError.Should().Contain("Resolved");
    }

    [Fact]
    public async Task No_configured_state_means_no_second_patch()
    {
        var handler = new CapturingHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"id":508}""");
        var tracker = new NoPushWorkTracker(Options(), new HttpClient(handler));

        var result = await tracker.UpdateWorkItemAsync(new WorkTrackerWorkItemSpec("508", "Livraison…"));

        // ADR-018 (#54) : ne rien tenter reste le bon geste, mais il doit se VOIR. « Non tente » et
        // « refuse par le process » demandent deux actions differentes — configurer un etat, ou
        // corriger celui qui l'est. Les confondre, c'est ce qui a fait passer l'alerte #48 pour un
        // incident isole pendant trois tickets.
        result.StateApplied.Should().BeFalse("aucun etat n'a ete pose, et le dire evite de le croire");
        result.State.Should().BeNull();
        result.StateError.Should().Contain("No delivery state is configured");
        result.StateError.Should().Contain("console", "un message d'etat doit dire ou agir");
        handler.Requests.Should().HaveCount(1, "leaving the state untouched must not cost a call");
    }

    [Fact]
    public async Task Unconfigured_ado_section_gives_an_explicit_error()
    {
        var tracker = new GitWorkTracker(new CodeIndexOptions(), new AdoOptions(), new HttpClient());

        var pr = () => tracker.CreatePullRequestAsync(new WorkTrackerPullRequestSpec("r", "s", "t", "x", "y"));
        (await pr.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("'Ado' section");

        var wi = () => tracker.UpdateWorkItemAsync(new WorkTrackerWorkItemSpec("1", "c"));
        await wi.Should().ThrowAsync<InvalidOperationException>();
    }
}
