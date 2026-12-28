using System.Net;
using System.Net.Http.Json;
using AuthService.Api.Features.Invitations;
using AuthService.Api.Features.Members;
using AuthService.Api.Features.Roles;
using AuthService.Api.Features.Signup;
using AuthService.IntegrationTests.Infrastructure;

namespace AuthService.IntegrationTests.Sec35;

/// <summary>SEC-35 (AUTH-324): a tenant sees an invited person's display name only once they have accepted.</summary>
public sealed class InviteeDisplayNameTests(PostgresContainerFixture postgres) : AuthApiTestBase(postgres)
{
    private const string OwnerEmail = "owner@acme.com";
    private const string Invitee = "pat@home.com";
    private const string Name = "Pat Person";

    [Fact]
    public async Task SEC35_AnInvitedPersonsNameIsNotShownUntilTheyAccept_EvenWhenTheInvitationIsDisabled()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await SignUpVerifiedAsync("Acme Ltd", OwnerEmail, ct);
        (await PostAsync(SignupEndpoints.Route, new { tenantName = "Home Co", email = Invitee, password = DefaultPassword, displayName = Name }, null, ct))
            .StatusCode.ShouldBe(HttpStatusCode.Created);
        await VerifyEmailAsync(Invitee, ct);
        var token = await TenantTokenAsync((await LoginForTokensAsync(OwnerEmail, ct)).AccessToken, owner.TenantId, ct);
        var created = await PostAsync(RoleEndpoints.Route, new CreateRoleRequest("Support", []), token, ct);
        var role = (await created.Content.ReadFromJsonAsync<RoleResponse>(Json, ct))!.Id;
        var invited = await PostAsync(InvitationEndpoints.InviteRoute, new InviteRequest(Invitee, [role], []), token, ct);
        invited.StatusCode.ShouldBe(HttpStatusCode.Created);
        var membershipId = (await invited.Content.ReadFromJsonAsync<InvitationResponse>(Json, ct))!.MembershipId;
        var link = await WaitForEmailTokenAsync(Invitee, "You have been invited to Acme Ltd");

        (await ListedAsync(membershipId, token, ct)).DisplayName.ShouldBeNull("still invited");

        var disabled = await SetStatusAsync(membershipId, "Disabled", token, ct);
        disabled.DisplayName.ShouldBeNull("the answer to disabling says no more than the list");
        (await ListedAsync(membershipId, token, ct)).DisplayName.ShouldBeNull("disabled without ever accepting");

        (await SetStatusAsync(membershipId, "Active", token, ct)).DisplayName.ShouldBeNull("enabling puts them back to Invited");

        var accept = await PostAsync(InvitationEndpoints.AcceptRoute, new AcceptInvitationRequest(link, null),
            (await LoginForTokensAsync(Invitee, ct)).AccessToken, ct);
        accept.StatusCode.ShouldBe(HttpStatusCode.OK);

        (await ListedAsync(membershipId, token, ct)).DisplayName.ShouldBe(Name);
        (await SetStatusAsync(membershipId, "Disabled", token, ct)).DisplayName.ShouldBe(Name, "they did join");
    }

    private async Task<MemberItem> ListedAsync(Guid membershipId, string token, CancellationToken ct) =>
        (await (await GetAsync(MemberEndpoints.Route, token, ct)).Content.ReadPageItemsAsync<MemberItem>(Json, ct))!
            .Single(member => member.MembershipId == membershipId);

    private async Task<MemberItem> SetStatusAsync(Guid membershipId, string status, string token, CancellationToken ct)
    {
        var response = await PatchJsonAsync(MemberEndpoints.MemberRouteFor(membershipId), $$"""{"status": "{{status}}"}""", token, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<MemberItem>(Json, ct))!;
    }
}
