using Famick.HomeManagement.Core.Interfaces;
using System.Linq;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Messaging.DTOs;
using Famick.HomeManagement.Messaging.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Famick.HomeManagement.Messaging.Tests.Unit.Services;

public class StubbleTemplateRendererTests
{
    private readonly StubbleTemplateRenderer _renderer;

    public StubbleTemplateRendererTests()
    {
        _renderer = new StubbleTemplateRenderer(NullLogger<StubbleTemplateRenderer>.Instance);
    }

    [Fact]
    public void ValidateAllTemplatesExist_AllTemplatesPresent_DoesNotThrow()
    {
        var act = () => _renderer.ValidateAllTemplatesExist();
        act.Should().NotThrow();
    }

    [Fact]
    public async Task RenderAsync_EmailVerification_RendersHouseholdName()
    {
        var data = new EmailVerificationData
        {
            HouseholdName = "The Smiths",
            VerificationLink = "famick://verify?token=abc123",
            Token = "abc123"
        };

        var result = await _renderer.RenderAsync(MessageType.EmailVerification, TransportChannel.EmailHtml, data);

        result.Should().Contain("The Smiths");
        result.Should().Contain("famick://verify?token=abc123");
        result.Should().Contain("abc123");
        // Should be wrapped in the layout
        result.Should().Contain("<!DOCTYPE html>");
    }

    [Fact]
    public async Task RenderAsync_EmailText_DoesNotWrapInLayout()
    {
        var data = new PasswordResetData
        {
            UserName = "John",
            ResetLink = "https://example.com/reset?token=xyz"
        };

        var result = await _renderer.RenderAsync(MessageType.PasswordReset, TransportChannel.EmailText, data);

        result.Should().Contain("John");
        result.Should().Contain("https://example.com/reset?token=xyz");
        result.Should().NotContain("<!DOCTYPE html>");
    }

    [Fact]
    public async Task RenderAsync_ExpiryPush_RendersTitle()
    {
        var data = new ExpiryData
        {
            Title = "3 items expiring soon",
            Summary = "2 expiring, 1 expired",
            ExpiredCount = 1,
            ExpiringSoonCount = 2
        };

        var result = await _renderer.RenderAsync(MessageType.Expiry, TransportChannel.Push, data);

        result.Should().Contain("3 items expiring soon");
    }

    [Fact]
    public async Task RenderAsync_WithLayoutContext_IncludesComplianceFooter()
    {
        var data = new LowStockData
        {
            Title = "2 items low",
            Summary = "2 below minimum",
            ItemCount = 2,
            LowStockItems = [new() { Name = "Milk", CurrentStock = 1, MinStockAmount = 3 }]
        };

        var layoutContext = new Dictionary<string, object>
        {
            {
                "complianceFooter", new Dictionary<string, object>
                {
                    { "CompanyName", "Test Co" },
                    { "UnsubscribeUrl", "https://example.com/unsub" },
                    { "PhysicalAddress", "123 Main St" }
                }
            }
        };

        var result = await _renderer.RenderAsync(
            MessageType.LowStock, TransportChannel.EmailHtml, data, layoutContext);

        result.Should().Contain("Test Co");
        result.Should().Contain("https://example.com/unsub");
        result.Should().Contain("123 Main St");
    }

    [Fact]
    public async Task RenderAsync_TransactionalWithoutLayoutContext_NoComplianceFooter()
    {
        var data = new WelcomeData
        {
            UserName = "Jane",
            Email = "jane@example.com",
            TemporaryPassword = "temp123",
            LoginUrl = "https://app.example.com"
        };

        var result = await _renderer.RenderAsync(
            MessageType.Welcome, TransportChannel.EmailHtml, data, layoutContext: null);

        result.Should().Contain("Jane");
        // No compliance footer section rendered (the CSS class exists in the style block, but no footer div)
        result.Should().NotContain("Unsubscribe");
    }

    [Fact]
    public async Task RenderSubjectAsync_RendersTemplateVariables()
    {
        var data = new ExpiryData { Title = "5 items expiring" };

        var result = await _renderer.RenderSubjectAsync(MessageType.Expiry, data);

        result.Should().Contain("5 items expiring");
    }

    [Fact]
    public async Task RenderAsync_CalendarReminder_AllChannelsRender()
    {
        var data = new CalendarReminderData
        {
            EventTitle = "Team Standup",
            StartTime = "09:00 UTC",
            StartDate = "2026-04-07"
        };

        var emailHtml = await _renderer.RenderAsync(MessageType.CalendarReminder, TransportChannel.EmailHtml, data);
        var emailText = await _renderer.RenderAsync(MessageType.CalendarReminder, TransportChannel.EmailText, data);
        var push = await _renderer.RenderAsync(MessageType.CalendarReminder, TransportChannel.Push, data);
        var inApp = await _renderer.RenderAsync(MessageType.CalendarReminder, TransportChannel.InApp, data);
        var sms = await _renderer.RenderAsync(MessageType.CalendarReminder, TransportChannel.Sms, data);

        emailHtml.Should().Contain("Team Standup");
        emailText.Should().Contain("Team Standup");
        push.Should().Contain("09:00 UTC");
        inApp.Should().Contain("09:00 UTC");
        sms.Should().Contain("Team Standup");
    }

    [Fact]
    public void HasTemplate_ExistingTemplate_ReturnsTrue()
    {
        _renderer.HasTemplate(MessageType.Expiry, TransportChannel.EmailHtml).Should().BeTrue();
    }

    [Fact]
    public void HasTemplate_NonExistentTemplate_ReturnsFalse()
    {
        // Transactional types don't have push templates
        _renderer.HasTemplate(MessageType.Welcome, TransportChannel.Push).Should().BeFalse();
    }

    [Fact]
    public async Task RenderAsync_MissingTemplate_ThrowsInvalidOperationException()
    {
        var data = new WelcomeData { UserName = "Test" };

        var act = () => _renderer.RenderAsync(MessageType.Welcome, TransportChannel.Push, data);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Template not found*");
    }

    [Fact]
    public async Task RenderAsync_TaskSummary_RendersConditionalSections()
    {
        var data = new TaskSummaryData
        {
            Title = "3 pending",
            TotalTasks = 3,
            IncompleteTodos = 2,
            OverdueChores = 1,
            OverdueMaintenance = 0
        };

        var result = await _renderer.RenderAsync(MessageType.TaskSummary, TransportChannel.EmailHtml, data);

        result.Should().Contain("2"); // todos count
        result.Should().Contain("1"); // chores count
        // OverdueMaintenance is 0, so HasMaintenance is false — section should not render
        result.Should().NotContain("vehicle maintenance");
    }

    // ---------------------------------------------------------------------
    // Expiry alert
    // ---------------------------------------------------------------------

    private static ExpiryData SampleExpiry() => new()
    {
        Title = "3 item(s) expiring soon",
        Summary = "1 expired; 2 expiring soon",
        DeepLinkUrl = "/stock",
        ExpiredCount = 1,
        ExpiringSoonCount = 2,
        ExpiringItems =
        [
            new ExpiryItemData
            {
                ProductName = "Milk", ExpiryDate = "2026-08-27",
                LocationName = "Fridge", IsExpired = true, DaysUntilExpiry = -2
            },
            new ExpiryItemData
            {
                ProductName = "Yoghurt", ExpiryDate = "2026-08-31",
                LocationName = "Fridge", IsExpired = false, DaysUntilExpiry = 1
            },
            new ExpiryItemData
            {
                ProductName = "Bread", ExpiryDate = "2026-09-02",
                LocationName = "Pantry", IsExpired = false, DaysUntilExpiry = 5
            }
        ]
    };

    [Fact]
    public async Task RenderAsync_Expiry_SeparatesExpiredFromExpiringSoon()
    {
        // Grouping is what makes the distinction survive without colour — several clients strip
        // inline colour, and colour alone excludes anyone who cannot distinguish it.
        var result = await _renderer.RenderAsync(
            MessageType.Expiry, TransportChannel.EmailHtml, SampleExpiry());

        result.Should().Contain("Already expired");
        result.Should().Contain("Expiring soon");

        // Expired first: it is the part that needs acting on today.
        result.IndexOf("Already expired", StringComparison.Ordinal)
            .Should().BeLessThan(result.IndexOf("Expiring soon", StringComparison.Ordinal));

        // Each item under the heading it belongs to.
        result.IndexOf("Milk", StringComparison.Ordinal)
            .Should().BeLessThan(result.IndexOf("Yoghurt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RenderAsync_Expiry_UsesStackedRowsRatherThanATable()
    {
        // A four-column table cannot be read on a phone; clients either scroll it sideways or
        // squeeze the columns until every cell wraps to one word per line.
        var result = await _renderer.RenderAsync(
            MessageType.Expiry, TransportChannel.EmailHtml, SampleExpiry());

        result.Should().NotContain("<th>");
        result.Should().NotContain("<td>");
        result.Should().Contain("class=\"item\"");
    }

    [Fact]
    public async Task RenderAsync_Expiry_ShowsEveryItemWithItsDateAndLocation()
    {
        var result = await _renderer.RenderAsync(
            MessageType.Expiry, TransportChannel.EmailHtml, SampleExpiry());

        foreach (var expected in new[] { "Milk", "Yoghurt", "Bread", "Fridge", "Pantry" })
        {
            result.Should().Contain(expected);
        }
    }

    [Fact]
    public async Task RenderAsync_Expiry_WithNothingExpired_OmitsThatSection()
    {
        // The heading must not appear over an empty list.
        var data = SampleExpiry();
        data.ExpiredCount = 0;
        data.ExpiringItems = data.ExpiringItems.Where(i => !i.IsExpired).ToList();

        var result = await _renderer.RenderAsync(
            MessageType.Expiry, TransportChannel.EmailHtml, data);

        result.Should().NotContain("Already expired");
        result.Should().Contain("Expiring soon");
    }

    [Fact]
    public async Task RenderAsync_Expiry_TextAlternativeMatchesTheGrouping()
    {
        // The plain-text part must not drift from the HTML; some clients only show this one.
        var result = await _renderer.RenderAsync(
            MessageType.Expiry, TransportChannel.EmailText, SampleExpiry());

        result.Should().Contain("ALREADY EXPIRED");
        result.Should().Contain("EXPIRING SOON");
        result.Should().Contain("Milk");
        result.Should().Contain("Bread");
        result.Should().NotContain("<div");
    }

    [Fact]
    public async Task RenderAsync_Expiry_LeadsWithHowLongIsLeft()
    {
        // Standing in a kitchen, "in 5 days" answers the question a calendar date makes the
        // reader work out for themselves.
        var result = await _renderer.RenderAsync(
            MessageType.Expiry, TransportChannel.EmailHtml, SampleExpiry());

        result.Should().Contain("Expired 2 days ago");
        result.Should().Contain("Expires tomorrow");
        result.Should().Contain("Expires in 5 days");
    }

    [Theory]
    [InlineData(-2, "Expired 2 days ago")]
    [InlineData(-1, "Expired yesterday")]
    [InlineData(0, "Expires today")]
    [InlineData(1, "Expires tomorrow")]
    [InlineData(5, "Expires in 5 days")]
    public void RelativeExpiry_ReadsNaturallyAtTheBoundaries(int days, string expected)
    {
        // The singular cases are where a naive "in N days" reads badly — "in 1 days",
        // "Expired 1 days ago" — and today has no plural form at all.
        new ExpiryItemData { DaysUntilExpiry = days }.RelativeExpiry.Should().Be(expected);
    }

    [Fact]
    public async Task RenderAsync_Expiry_SurvivesAClientStrippingTheStylesheet()
    {
        // Several clients drop <style> — Gmail's mobile app does for non-Gmail accounts — so
        // the rows must carry their own structural styling rather than depending on it.
        var result = await _renderer.RenderAsync(
            MessageType.Expiry, TransportChannel.EmailHtml, SampleExpiry());

        var withoutStylesheet = System.Text.RegularExpressions.Regex.Replace(
            result, "<style.*?</style>", string.Empty,
            System.Text.RegularExpressions.RegexOptions.Singleline);

        // Still separated, still legible: a border between rows, muted meta text, and a button
        // that still looks like one.
        withoutStylesheet.Should().Contain("border-bottom:1px solid");
        withoutStylesheet.Should().Contain("color:#666666");
        withoutStylesheet.Should().Contain("background-color:#518751");
        withoutStylesheet.Should().Contain("Already expired");
    }

    // ---------------------------------------------------------------------
    // Rendering without an embedded stylesheet
    // ---------------------------------------------------------------------

    private static string StripStylesheet(string html) =>
        System.Text.RegularExpressions.Regex.Replace(
            html, "<style.*?</style>", string.Empty,
            System.Text.RegularExpressions.RegexOptions.Singleline);

    [Fact]
    public async Task RenderAsync_TheShell_KeepsItsBrandingWithoutTheStylesheet()
    {
        // Gmail's mobile app strips <style> for non-Gmail accounts. Everything the branding
        // depends on used to live there, so those readers received unstyled text.
        var html = await _renderer.RenderAsync(
            MessageType.Expiry, TransportChannel.EmailHtml, SampleExpiry());

        var stripped = StripStylesheet(html);

        stripped.Should().Contain("#518751", "the header bar carries its own colour");
        stripped.Should().Contain("max-width: 640px", "long lines would otherwise run the window width");
        stripped.Should().Contain("padding: 28px 24px 24px", "content would otherwise sit flush to the edge");
        // The compliance footer is not asserted here: it renders only when MessageService
        // supplies the complianceFooter data, which this renderer-level test does not.
    }

    [Fact]
    public async Task RenderAsync_TheHeader_DoesNotRelyOnFlexbox()
    {
        // Flexbox is not reliable in email clients; a single-row table is the primitive they
        // all agree on.
        var html = await _renderer.RenderAsync(
            MessageType.Expiry, TransportChannel.EmailHtml, SampleExpiry());

        html.Should().NotContain("display: flex");
        html.Should().Contain("class=\"header\"");
    }

    [Theory]
    [MemberData(nameof(EveryHtmlTemplate))]
    public async Task RenderAsync_EveryTemplate_StylesItsButtonInline(MessageType type, IMessageData data)
    {
        // The call to action is the one element that must survive a stripped stylesheet in
        // every message that has one.
        var stripped = StripStylesheet(
            await _renderer.RenderAsync(type, TransportChannel.EmailHtml, data));

        if (!stripped.Contains("class=\"button\"")) return;

        stripped.Should().Contain(
            "background-color:#518751",
            $"the {type} button must carry its own colour");
    }

    public static TheoryData<MessageType, IMessageData> EveryHtmlTemplate() => new()
    {
        { MessageType.Expiry, SampleExpiry() },
        { MessageType.LowStock, new LowStockData
            {
                Title = "2 item(s) running low", Summary = "2 below minimum", DeepLinkUrl = "/stock",
                ItemCount = 2,
                LowStockItems =
                [
                    new() { Name = "Rice", CurrentStock = 1, MinStockAmount = 3 },
                    new() { Name = "Olive oil", CurrentStock = 0, MinStockAmount = 2 }
                ]
            } },
        { MessageType.EmailVerification, new EmailVerificationData
            {
                HouseholdName = "The Smiths",
                VerificationLink = "https://app.example.com/verify-email?token=abc",
                Token = "abc"
            } },
        { MessageType.PasswordReset, new PasswordResetData
            {
                UserName = "John", ResetLink = "https://example.com/reset?token=xyz"
            } },
        { MessageType.AdminPasswordReset, SampleAdminPasswordReset() },
        { MessageType.HouseholdLinked, new HouseholdLinkedData { OtherHousehold = "The Smiths", DeepLinkUrl = "/contacts" } },
        { MessageType.HouseholdLinkBroken, new HouseholdLinkBrokenData
            {
                OtherHousehold = "The Smiths", CopiesKept = true, DeepLinkUrl = "/contacts"
            } },
        { MessageType.LinkedHouseholdJoined, new LinkedHouseholdJoinedData
            {
                MemberName = "Ann", OtherHousehold = "The Smiths", DeepLinkUrl = "/contacts"
            } },
        { MessageType.LinkedHouseholdInvitation, SampleLinkedHouseholdInvitation() },
        { MessageType.LinkedHouseholdRequest, SampleLinkedHouseholdRequest() },
        { MessageType.HouseholdDeviceApproved, SampleHouseholdDeviceApproved() },
    };

    private static HouseholdDeviceApprovedData SampleHouseholdDeviceApproved() => new()
    {
        UserName = "Ann", DeviceName = "Den TV", ApprovedByName = "Joe Smith", HouseholdName = "The Smiths",
        DevicesLink = "https://example.com/settings/devices"
    };

    [Theory]
    [InlineData(TransportChannel.EmailHtml)]
    [InlineData(TransportChannel.EmailText)]
    public async Task RenderAsync_HouseholdDeviceApproved_SaysWhoApprovedWhatAndWhereToRevokeIt(TransportChannel channel)
    {
        var result = await _renderer.RenderAsync(MessageType.HouseholdDeviceApproved, channel, SampleHouseholdDeviceApproved());

        foreach (var expected in new[] { "Ann", "Den TV", "Joe Smith", "The Smiths", "https://example.com/settings/devices", "revoke" })
            result.Should().Contain(expected);
    }

    [Fact]
    public async Task RenderSubjectAsync_HouseholdDeviceApproved_NamesTheHousehold()
    {
        var subject = await _renderer.RenderSubjectAsync(MessageType.HouseholdDeviceApproved, SampleHouseholdDeviceApproved());

        subject.Should().Be("A Device Was Signed In to The Smiths - Famick Home Management");
    }

    // Household names are free text and often already read "The … Household" (#316).
    [Theory]
    [InlineData(TransportChannel.EmailHtml)]
    [InlineData(TransportChannel.EmailText)]
    public async Task RenderAsync_HouseholdInvitation_NamesTheHouseholdWithoutWrappingIt(TransportChannel channel)
    {
        var result = await _renderer.RenderAsync(MessageType.HouseholdInvitation, channel, new HouseholdInvitationData
        {
            UserName = "Liam", HouseholdName = "The Bennett Household", InvitedByName = "David Bennett",
            AcceptLink = "https://example.com/accept-invitation?token=xyz", ExpiresInDays = 7,
        });

        result.Should().Contain("David Bennett has invited you to join their household,");
        result.Should().Contain("The Bennett Household");
        result.Should().NotContain("the The Bennett Household household");
    }

    [Theory]
    [InlineData(TransportChannel.EmailHtml)]
    [InlineData(TransportChannel.EmailText)]
    public async Task RenderAsync_HouseholdInvitationExistingAccount_NamesTheHouseholdWithoutWrappingIt(TransportChannel channel)
    {
        var result = await _renderer.RenderAsync(MessageType.HouseholdInvitationExistingAccount, channel, new HouseholdInvitationExistingAccountData
        {
            HouseholdName = "The Bennett Household", InvitedByName = "David Bennett", LoginLink = "https://example.com/login",
        });

        result.Should().Contain("David Bennett has invited this email address to join their household,");
        result.Should().NotContain("the The Bennett Household household");
    }

    private static LinkedHouseholdInvitationData SampleLinkedHouseholdInvitation() => new()
    {
        UserName = "Ann", InvitedByName = "Joe Smith", FromHousehold = "The Smiths",
        HouseholdName = "The Jones household", AcceptLink = "https://example.com/claim-household?token=xyz",
        ExpiresInDays = 14,
    };

    private static LinkedHouseholdRequestData SampleLinkedHouseholdRequest() => new()
    {
        UserName = "Ann", InvitedByName = "Joe Smith", FromHousehold = "The Smiths",
        AcceptLink = "https://example.com/household-link-request?token=xyz", ExpiresInDays = 14,
    };

    [Theory]
    [InlineData(TransportChannel.EmailHtml)]
    [InlineData(TransportChannel.EmailText)]
    public async Task RenderAsync_LinkedHouseholdInvitation_NamesTheSenderAndTheNewHousehold(TransportChannel channel)
    {
        var result = await _renderer.RenderAsync(MessageType.LinkedHouseholdInvitation, channel, SampleLinkedHouseholdInvitation());

        result.Should().Contain("Joe Smith from The Smiths set up The Jones household");
        result.Should().Contain("https://example.com/claim-household?token=xyz");
        result.Should().Contain("14 days");
    }

    [Theory]
    [InlineData(TransportChannel.EmailHtml)]
    [InlineData(TransportChannel.EmailText)]
    public async Task RenderAsync_LinkedHouseholdRequest_NamesTheSenderAndAsksToSignIn(TransportChannel channel)
    {
        var result = await _renderer.RenderAsync(MessageType.LinkedHouseholdRequest, channel, SampleLinkedHouseholdRequest());

        result.Should().Contain("Joe Smith from The Smiths would like to link their household with yours");
        result.Should().Contain("https://example.com/household-link-request?token=xyz");
        result.Should().Contain("sign in");
    }

    [Fact]
    public async Task RenderSubjectAsync_LinkedHouseholdInvitationAndRequest_HaveSubjects()
    {
        (await _renderer.RenderSubjectAsync(MessageType.LinkedHouseholdInvitation, SampleLinkedHouseholdInvitation()))
            .Should().Be("Joe Smith set up a Famick household for you");
        (await _renderer.RenderSubjectAsync(MessageType.LinkedHouseholdRequest, SampleLinkedHouseholdRequest()))
            .Should().Be("The Smiths would like to link households");
    }

    [Theory]
    [InlineData(true, "ordinary contacts you can edit")]
    [InlineData(false, "have been removed from your contacts")]
    public async Task RenderAsync_HouseholdLinkBroken_SaysWhatHappenedToTheCopies(bool copiesKept, string expected)
    {
        var data = new HouseholdLinkBrokenData { OtherHousehold = "The Smiths", CopiesKept = copiesKept };

        var html = await _renderer.RenderAsync(MessageType.HouseholdLinkBroken, TransportChannel.EmailHtml, data);
        var text = await _renderer.RenderAsync(MessageType.HouseholdLinkBroken, TransportChannel.EmailText, data);

        html.Should().Contain(expected);
        text.Should().Contain(expected);
        text.Should().Contain("The Smiths unlinked from your household");
    }

    [Theory]
    [InlineData(TransportChannel.Sms, true, "stay in your contacts")]
    [InlineData(TransportChannel.Sms, false, "were removed from your contacts")]
    [InlineData(TransportChannel.Push, true, "stay in your contacts")]
    [InlineData(TransportChannel.Push, false, "were removed from your contacts")]
    [InlineData(TransportChannel.InApp, true, "stay in your contacts")]
    [InlineData(TransportChannel.InApp, false, "were removed from your contacts")]
    public async Task RenderAsync_HouseholdLinkBroken_ShortChannelsSayWhatHappenedToTheCopies(
        TransportChannel channel, bool copiesKept, string expected)
    {
        var data = new HouseholdLinkBrokenData { OtherHousehold = "The Smiths", CopiesKept = copiesKept };

        var result = await _renderer.RenderAsync(MessageType.HouseholdLinkBroken, channel, data);

        result.Should().Contain(expected);
    }

    private static AdminPasswordResetData SampleAdminPasswordReset() => new()
    {
        UserName = "Ann", ResetLink = "https://example.com/reset-password?token=xyz", ExpiresInHours = 24
    };

    [Theory]
    [InlineData(TransportChannel.EmailHtml)]
    [InlineData(TransportChannel.EmailText)]
    public async Task RenderAsync_AdminPasswordReset_SaysTheOldPasswordStoppedWorking(TransportChannel channel)
    {
        // The member did not ask for this. The self-service copy ("if you didn't request this, your
        // password is unchanged") would be false, because the admin reset already ended it.
        var result = await _renderer.RenderAsync(MessageType.AdminPasswordReset, channel, SampleAdminPasswordReset());

        result.Should().Contain("Ann");
        result.Should().Contain("https://example.com/reset-password?token=xyz");
        result.Should().Contain("24 hours");
        result.Should().Contain("no longer works");
        result.Should().NotContain("remain unchanged");
    }

    [Fact]
    public async Task RenderSubjectAsync_AdminPasswordReset_HasASubject()
    {
        var subject = await _renderer.RenderSubjectAsync(MessageType.AdminPasswordReset, SampleAdminPasswordReset());

        subject.Should().Be("Your Password Was Reset - Famick Home Management");
    }

    [Fact]
    public async Task RenderAsync_LowStock_UsesStackedRowsRatherThanATable()
    {
        // Same three-column problem the expiry alert had: the amount columns squeeze until
        // they wrap to one word per line.
        var data = new LowStockData
        {
            Title = "1 item running low", Summary = "1 below minimum",
            ItemCount = 1,
            LowStockItems = [new() { Name = "Rice", CurrentStock = 1, MinStockAmount = 3 }]
        };

        var result = await _renderer.RenderAsync(MessageType.LowStock, TransportChannel.EmailHtml, data);

        result.Should().NotContain("<th>");
        result.Should().NotContain("<td>Rice</td>");
        result.Should().Contain("Rice");
        result.Should().Contain("minimum 3");
    }
}
