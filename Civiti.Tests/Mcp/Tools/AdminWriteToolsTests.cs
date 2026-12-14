using System.Text.Json;
using Civiti.Application.Services;
using Civiti.Domain.Entities;
using Civiti.Mcp.Authorization;
using Civiti.Mcp.Tools;
using FluentAssertions;
using Moq;

namespace Civiti.Tests.Mcp.Tools;

public class AdminWriteToolsTests : IDisposable
{
    private static readonly AdminContext Admin = new("admin-sub", Guid.NewGuid(), "claude-code");

    private readonly Mock<IMcpAdminContext> _gate = new();
    private readonly AdminWriteRateLimits _limits = new();

    public void Dispose() => _limits.Dispose();

    private void GateAllows() =>
        _gate.Setup(g => g.RequireAdminWriteAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(CitizenAuthResult<AdminContext>.FromContext(Admin));

    private AdminWriteTools Tools(IMcpPendingAdminActionService service) => new(service, _gate.Object, _limits);

    private static JsonElement Json(object result) => JsonSerializer.SerializeToElement(result);

    private static string? Reason(object result) =>
        Json(result).TryGetProperty("reason", out var r) ? r.GetString() : null;

    private static PendingAdminActionResult Proposed() => new(PendingAdminActionOutcome.Proposed, "Proposed.",
        new PendingAdminActionSummary { PendingActionId = Guid.NewGuid(), IssueTitle = "Groapă", WhatHappens = "Approving publishes the issue." });

    // ── The gate comes first, for every write tool, confirm and cancel included ──

    [Theory]
    [InlineData("unauthenticated")]
    [InlineData("missing_scope")]
    [InlineData("not_admin")]
    [InlineData("mcp_admin_disabled")]
    public async Task EveryWriteTool_ReturnsTheGatePayload_AndTouchesNothing(string reason)
    {
        _gate.Setup(g => g.RequireAdminWriteAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(CitizenAuthResult<AdminContext>.Rejected(reason, "refused"));
        var service = new Mock<IMcpPendingAdminActionService>(MockBehavior.Strict);
        var tools = Tools(service.Object);

        Reason(await tools.ProposeApproveIssue(Guid.NewGuid(), DateTimeOffset.UtcNow)).Should().Be(reason);
        Reason(await tools.ProposeRejectIssue(Guid.NewGuid(), DateTimeOffset.UtcNow, "Duplicat")).Should().Be(reason);
        Reason(await tools.ProposeRequestChanges(Guid.NewGuid(), DateTimeOffset.UtcNow, "O poză")).Should().Be(reason);
        Reason(await tools.ConfirmAdminAction(Guid.NewGuid())).Should().Be(reason);
        Reason(await tools.CancelAdminAction(Guid.NewGuid())).Should().Be(reason);
    }

    [Fact]
    public void AllWriteToolsAreAdminTools()
    {
        McpAdminToolVisibility.AdminToolNames.Should().Contain(
            ["propose_approve_issue", "propose_reject_issue", "propose_request_changes", "confirm_admin_action", "cancel_admin_action"]);
    }

    // ── Propose ──

    [Fact]
    public async Task Propose_ReturnsThePendingIdTheSummaryAndTheNextStep_AndChangesNothingItself()
    {
        GateAllows();
        var service = new Mock<IMcpPendingAdminActionService>();
        PendingAdminActionResult proposed = Proposed();
        service.Setup(s => s.ProposeAsync(It.IsAny<PendingAdminActor>(), McpPendingAdminActionType.Approve, It.IsAny<Guid>(), It.IsAny<DateTime>(), null, "ok", It.IsAny<CancellationToken>()))
            .ReturnsAsync(proposed);

        var result = await Tools(service.Object).ProposeApproveIssue(Guid.NewGuid(), DateTimeOffset.UtcNow, "ok");

        Json(result).GetProperty("ok").GetBoolean().Should().BeTrue();
        Json(result).GetProperty("pendingActionId").GetGuid().Should().Be(proposed.Proposal!.PendingActionId);
        Json(result).GetProperty("nextStep").GetString().Should().Contain("confirm_admin_action").And.Contain("explicitly says yes");
        service.Verify(s => s.ConfirmAsync(It.IsAny<PendingAdminActor>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Propose_PassesTheAdminAndTheirClientThrough()
    {
        GateAllows();
        PendingAdminActor? actor = null;
        var service = new Mock<IMcpPendingAdminActionService>();
        service.Setup(s => s.ProposeAsync(It.IsAny<PendingAdminActor>(), It.IsAny<McpPendingAdminActionType>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<PendingAdminActor, McpPendingAdminActionType, Guid, DateTime, string?, string?, CancellationToken>((a, _, _, _, _, _, _) => actor = a)
            .ReturnsAsync(Proposed());

        await Tools(service.Object).ProposeRejectIssue(Guid.NewGuid(), DateTimeOffset.UtcNow, "Duplicat");

        actor.Should().Be(new PendingAdminActor(Admin.SupabaseUserId, Admin.InternalUserId, Admin.ClientId));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ProposeReject_WithoutAReason_IsInvalid(string reason)
    {
        GateAllows();
        var service = new Mock<IMcpPendingAdminActionService>(MockBehavior.Strict);

        Reason(await Tools(service.Object).ProposeRejectIssue(Guid.NewGuid(), DateTimeOffset.UtcNow, reason)).Should().Be("invalid_input");
    }

    [Fact]
    public async Task ProposeRequestChanges_OverTheLimit_IsInvalid()
    {
        GateAllows();
        var service = new Mock<IMcpPendingAdminActionService>(MockBehavior.Strict);

        Reason(await Tools(service.Object).ProposeRequestChanges(Guid.NewGuid(), DateTimeOffset.UtcNow, new string('x', 2001))).Should().Be("invalid_input");
    }

    [Fact]
    public async Task Propose_IsLimitedPerAdmin()
    {
        GateAllows();
        var service = new Mock<IMcpPendingAdminActionService>();
        service.Setup(s => s.ProposeAsync(It.IsAny<PendingAdminActor>(), It.IsAny<McpPendingAdminActionType>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Proposed());
        var tools = Tools(service.Object);

        for (var i = 0; i < AdminWriteRateLimits.PerMinute; i++)
        {
            Reason(await tools.ProposeApproveIssue(Guid.NewGuid(), DateTimeOffset.UtcNow)).Should().BeNull($"call {i + 1} is within the limit");
        }

        Reason(await tools.ProposeApproveIssue(Guid.NewGuid(), DateTimeOffset.UtcNow)).Should().Be("rate_limited");
        service.Verify(s => s.ProposeAsync(It.IsAny<PendingAdminActor>(), It.IsAny<McpPendingAdminActionType>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(AdminWriteRateLimits.PerMinute));
    }

    [Fact]
    public async Task Confirm_IsLimitedPerAdmin_Separately()
    {
        GateAllows();
        var service = new Mock<IMcpPendingAdminActionService>();
        service.Setup(s => s.ConfirmAsync(It.IsAny<PendingAdminActor>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PendingAdminActionResult(PendingAdminActionOutcome.Applied, "Done.", NewStatus: "Active"));
        var tools = Tools(service.Object);

        for (var i = 0; i < AdminWriteRateLimits.PerMinute; i++)
        {
            await tools.ConfirmAdminAction(Guid.NewGuid());
        }

        Reason(await tools.ConfirmAdminAction(Guid.NewGuid())).Should().Be("rate_limited");
    }

    // ── Confirm and cancel outcomes ──

    [Theory]
    [InlineData(PendingAdminActionOutcome.NotFound, "pending_action_not_found")]
    [InlineData(PendingAdminActionOutcome.Expired, "pending_action_expired")]
    [InlineData(PendingAdminActionOutcome.AlreadyResolved, "pending_action_already_resolved")]
    [InlineData(PendingAdminActionOutcome.IssueChanged, "issue_changed")]
    [InlineData(PendingAdminActionOutcome.Failed, "service_error")]
    public async Task Confirm_MapsEachOutcome(PendingAdminActionOutcome outcome, string reason)
    {
        GateAllows();
        var service = new Mock<IMcpPendingAdminActionService>();
        service.Setup(s => s.ConfirmAsync(It.IsAny<PendingAdminActor>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PendingAdminActionResult(outcome, "why"));

        var result = await Tools(service.Object).ConfirmAdminAction(Guid.NewGuid());

        Reason(result).Should().Be(reason);
        Json(result).GetProperty("message").GetString().Should().Be("why");
    }

    [Fact]
    public async Task Confirm_Applied_ReportsTheNewStatus()
    {
        GateAllows();
        var service = new Mock<IMcpPendingAdminActionService>();
        service.Setup(s => s.ConfirmAsync(It.IsAny<PendingAdminActor>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PendingAdminActionResult(PendingAdminActionOutcome.Applied, "Done.", NewStatus: "Active"));

        var result = await Tools(service.Object).ConfirmAdminAction(Guid.NewGuid());

        Json(result).GetProperty("ok").GetBoolean().Should().BeTrue();
        Json(result).GetProperty("newStatus").GetString().Should().Be("Active");
    }

    [Theory]
    [InlineData(PendingAdminActionOutcome.Cancelled, null)]
    [InlineData(PendingAdminActionOutcome.AlreadyResolved, "pending_action_already_resolved")]
    public async Task Cancel_MapsItsOutcome(PendingAdminActionOutcome outcome, string? reason)
    {
        GateAllows();
        var service = new Mock<IMcpPendingAdminActionService>();
        service.Setup(s => s.CancelAsync(It.IsAny<PendingAdminActor>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PendingAdminActionResult(outcome, "msg"));

        Reason(await Tools(service.Object).CancelAdminAction(Guid.NewGuid())).Should().Be(reason);
    }
}
