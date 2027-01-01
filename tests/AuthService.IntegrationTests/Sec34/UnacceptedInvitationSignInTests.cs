using System.Net;
using System.Net.Http.Json;
using AuthService.Api.Features.Invitations;
using AuthService.Api.Features.Members;
using AuthService.Api.Features.Roles;
using AuthService.Api.Features.Tenants;
using AuthService.IntegrationTests.Infrastructure;

namespace AuthService.IntegrationTests.Sec34;

/// <summary>SEC-34 (AUTH-323): an invitation nobody accepted says nothing about whether the person's access was removed.</summary>
public sealed class UnacceptedInvitationSignInTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string Invitee = "pat@home.com";

    [Fact]
    public async Task SEC34_APersonWhoseOnlyMembershipIsADisabledUnacceptedInvitationCanSignInRefreshAndCreateAnOrganisation()
    {
        var ct = TestContext.Current.CancellationToken;
        var acme = await OrganisationAsync("Acme Ltd", "owner@acme.com", ct);
        var invitation = await InviteAsync(acme, ct);

        // A new address: the person gets a password through "forgot password" without ever accepting.
        await SetPasswordThroughResetAsync(ct);
        await SetStatusAsync(acme, invitation.MembershipId, "Disabled", ct);

        var session = await LoginForTokensAsync(Invitee, ct);
        (await RefreshAsync(session.RefreshToken, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CreateOrganisationAsync(session.AccessToken, ct)).StatusCode.ShouldBe(HttpStatusCode.Created);

        // The disabled invitation itself stays unusable.
        var accept = await PostAsync(InvitationEndpoints.AcceptRoute, new AcceptInvitationRequest(invitation.Link, null), session.AccessToken, ct);
        accept.StatusCode.ShouldBe(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task SEC34_APlatformAdminCanMakeSuchAPersonTheOwnerOfATestOrganisation()
    {
        var ct = TestContext.Current.CancellationToken;
        var acme = await OrganisationAsync("Acme Ltd", "owner@acme.com", ct);
        var invitation = await InviteAsync(acme, ct);
        await SetPasswordThroughResetAsync(ct);
        await SetStatusAsync(acme, invitation.MembershipId, "Disabled", ct);

        (await CreateTestOrganisationAsync(ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SEC34_APersonWhoseAcceptedMembershipsAreAllDisabledIsRefusedWhateverOtherInvitationsTheyHave(bool disableTheInvitation)
    {
        var ct = TestContext.Current.CancellationToken;
        var acme = await OrganisationAsync("Acme Ltd", "owner@acme.com", ct);
        var other = await OrganisationAsync("Other Ltd", "owner@other.com", ct);

        // They join Acme, sign in, and are then removed there.
        var joined = await InviteAsync(acme, ct);
        (await PostAsync(InvitationEndpoints.AcceptRoute, new AcceptInvitationRequest(joined.Link, DefaultPassword), null, ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        var session = await LoginForTokensAsync(Invitee, ct);
        var pending = await InviteAsync(other, ct);
        await SetStatusAsync(acme, joined.MembershipId, "Disabled", ct);
        if (disableTheInvitation)
        {
            await SetStatusAsync(other, pending.MembershipId, "Disabled", ct);
        }

        if (!disableTheInvitation)
        {
            // Nor does the pending link let them back in: an existing account has to sign in first, and cannot.
            var accept = await PostAsync(InvitationEndpoints.AcceptRoute, new AcceptInvitationRequest(pending.Link, null), null, ct);
            accept.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        var login = await LoginAsync(Invitee, DefaultPassword, ct);
        var refresh = await RefreshAsync(session.RefreshToken, ct);
        var create = await CreateOrganisationAsync(session.AccessToken, ct);
        var testOrganisation = await CreateTestOrganisationAsync(ct);

        foreach (var refused in new[] { login, refresh, create })
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await ReadProblemAsync(refused, ct)).Code.ShouldBe("account_disabled");
        }

        testOrganisation.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ReadProblemAsync(testOrganisation, ct)).Code.ShouldBe("owner_disabled");
    }

    private sealed record Organisation(string Name, string Token, Guid Role);

    private sealed record SentInvitation(Guid MembershipId, string Link);

    private async Task<Organisation> OrganisationAsync(string name, string ownerEmail, CancellationToken ct)
    {
        var owner = await SignUpVerifiedAsync(name, ownerEmail, ct);
        var token = await TenantTokenAsync((await LoginForTokensAsync(ownerEmail, ct)).AccessToken, owner.TenantId, ct);
        var created = await PostAsync(RoleEndpoints.Route, new CreateRoleRequest("Support", []), token, ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        return new Organisation(name, token, (await created.Content.ReadFromJsonAsync<RoleResponse>(Json, ct))!.Id);
    }

    private async Task<SentInvitation> InviteAsync(Organisation organisation, CancellationToken ct)
    {
        var response = await PostAsync(InvitationEndpoints.InviteRoute, new InviteRequest(Invitee, [organisation.Role], []), organisation.Token, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var membershipId = (await response.Content.ReadFromJsonAsync<InvitationResponse>(Json, ct))!.MembershipId;
        return new SentInvitation(membershipId, await WaitForEmailTokenAsync(Invitee, $"You have been invited to {organisation.Name}"));
    }

    private async Task SetPasswordThroughResetAsync(CancellationToken ct)
    {
        (await ForgotPasswordAsync(Invitee, ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await ResetPasswordAsync(await WaitForResetTokenAsync(Invitee), DefaultPassword, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private async Task SetStatusAsync(Organisation organisation, Guid membershipId, string status, CancellationToken ct) =>
        (await PatchJsonAsync(MemberEndpoints.MemberRouteFor(membershipId), $$"""{"status": "{{status}}"}""", organisation.Token, ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

    private Task<HttpResponseMessage> CreateOrganisationAsync(string identityToken, CancellationToken ct) =>
        PostAsync(CreateTenantEndpoints.Route, new CreateTenantRequest("Pat's own"), identityToken, ct);

    private async Task<HttpResponseMessage> CreateTestOrganisationAsync(CancellationToken ct)
    {
        var admin = (await CreatePlatformAdminAsync("ops@platform.test", ct)).AccessToken;
        var product = await CreateActiveProductAsync(admin, "whatsapp-saas", ct);
        return await PostAsync($"/api/auth/admin/applications/{product.Id}/test-organisations",
            new { name = "Sandbox", ownerEmail = Invitee }, admin, ct);
    }
}
