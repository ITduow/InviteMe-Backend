using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.AI;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using static InviteMe.IntegrationTests.WalkInDeskFlowTests;

namespace InviteMe.IntegrationTests;

// Every reception has its own invitations and every person belongs to one of them: names, contacts, answers and letters must follow.
public sealed class InvitationRegressionTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task EditingAGuestSavesTheirPhoneAndEmail() => Desk("inv-contact", 20, 20, async desk =>
    {
        var guest = await desk.Invite("Nguyễn Văn An");
        async Task<PlanningGuestDto> Edit(string? phone, string? email, string note)
        {
            guest = await Read<PlanningGuestDto>(await desk.Owner.PutAsJsonAsync($"{desk.Planning}/guests/{guest.Id}",
                new UpdatePlanningGuest(guest.Version, "Nguyễn Văn An", null, "GROOM", GuestGroupKind.FRIENDS, phone, note, email)));
            return guest;
        }
        async Task<(string?, string?, string?)> Saved() => await desk.Db.Set<Guest>().AsNoTracking()
            .Where(p => p.ReceptionInvitationId == guest.Id).Select(p => new ValueTuple<string?, string?, string?>(p.Phone, p.Email, p.Note)).SingleAsync();

        await Edit("0901234567", "an@example.test", "Bàn gần cửa");
        Assert.Equal(("0901234567", "an@example.test"), (guest.Phone, guest.Email));
        Assert.Equal(("0901234567", "an@example.test", "Bàn gần cửa"), await Saved());
        // Changing only the note keeps the contacts; an empty field clears them.
        await Edit("0901234567", "an@example.test", "Ăn chay");
        Assert.Equal(("0901234567", "an@example.test", "Ăn chay"), await Saved());
        await Edit(null, " ", "Ăn chay");
        Assert.Equal((null, null, "Ăn chay"), await Saved());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task TheInvitationNamesEveryInvitedPersonAsTheyAreCalledNow() => Desk("inv-names", 20, 20, async desk =>
    {
        var design = $"/api/weddings/{desk.WeddingId}/invitation-design";
        var draft = await Read<InvitationDesignDto>(await desk.Owner.PutAsJsonAsync(design, new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Card"))));
        await Read<InvitationDesignDto>(await desk.Owner.PostAsJsonAsync(design + "/publish", new PublishInvitationDesign(draft.Version, 0)));
        async Task<(string Card, string Seats, string? Honorific)> Public(PlanningGuestDto guest)
        {
            var path = "/api/guest-invitations/" + guest.InvitationPath!.Split('/').Last();
            var card = await Read<PublicInvitationDto>(await desk.Anon.GetAsync(path));
            var seats = await Read<GuestSeatsDto>(await desk.Anon.GetAsync(path + "/seats"));
            return (card.RecipientLabel!, seats.RecipientName, seats.Honorific);
        }
        async Task<PlanningGuestDto> Listed(PlanningGuestDto guest) =>
            (await desk.Owner.GetFromJsonAsync<PlanningGuestPage>($"{desk.Planning}/guests"))!.Items.Single(g => g.Id == guest.Id);

        var pair = await desk.Invite("Nguyễn Văn An", "Trần Thị Hoa");
        var solo = await desk.Invite("Lê Văn Cũ");
        await desk.Db.Set<Guest>().Where(p => p.FullName == "Nguyễn Văn An").ExecuteUpdateAsync(s => s.SetProperty(p => p.Honorific, "Anh"));
        // The group label is a private note of the couple, and it still carries the name typed first.
        await desk.Db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(i => i.Id == pair.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.PartyName, "Nhóm đòi nợ"));
        await desk.Db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(i => i.Id == solo.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.PartyName, "Lê Văn Cũ"));

        // Both people are named and the private label never shows. "Anh" belongs to one of them, so only that name carries it.
        Assert.Equal(("anh Nguyễn Văn An & Trần Thị Hoa", "Nguyễn Văn An & Trần Thị Hoa", null), await Public(pair));
        Assert.Equal(("Nguyễn Văn An & Trần Thị Hoa", null), ((await Listed(pair)).RecipientName, (await Listed(pair)).Honorific));

        // When both are "Bác" the invitation says so.
        await desk.Db.Set<Guest>().Where(p => p.ReceptionInvitationId == pair.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Honorific, "Bác"));
        Assert.Equal(("bác Nguyễn Văn An & Trần Thị Hoa", "Nguyễn Văn An & Trần Thị Hoa", "Bác"), await Public(pair));

        solo = await Read<PlanningGuestDto>(await desk.Owner.PutAsJsonAsync($"{desk.Planning}/guests/{solo.Id}",
            new UpdatePlanningGuest((await Listed(solo)).Version, "Lê Văn Mới", "Bác", "GROOM", GuestGroupKind.FRIENDS, null, null, null)));
        Assert.Equal("Lê Văn Mới", solo.RecipientName);
        Assert.Equal(("bác Lê Văn Mới", "Lê Văn Mới", "Bác"), await Public(solo));
        Assert.Equal(("Lê Văn Mới", "Bác"), ((await Listed(solo)).RecipientName, (await Listed(solo)).Honorific));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task APersonalInvitationLinkNamesItsReaderFirstAndADamagedOneStillOpens() => Desk("inv-for", 20, 20, async desk =>
    {
        var design = $"/api/weddings/{desk.WeddingId}/invitation-design";
        var draft = await Read<InvitationDesignDto>(await desk.Owner.PutAsJsonAsync(design, new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Card"))));
        await Read<InvitationDesignDto>(await desk.Owner.PostAsJsonAsync(design + "/publish", new PublishInvitationDesign(draft.Version, 0)));
        var pair = await desk.Invite("Nguyễn Văn An", "Trần Thị Hoa");
        var stranger = await desk.Invite("Lê Văn Tám");
        await desk.Db.Set<Guest>().Where(p => p.FullName == "Nguyễn Văn An").ExecuteUpdateAsync(s => s.SetProperty(p => p.Honorific, "Chú"));
        await desk.Db.Set<Guest>().Where(p => p.FullName == "Trần Thị Hoa").ExecuteUpdateAsync(s => s.SetProperty(p => p.Honorific, "Cô"));
        var people = await desk.Db.Set<Guest>().AsNoTracking().ToDictionaryAsync(p => p.FullName, p => p.Id);
        var link = "/api/guest-invitations/" + pair.InvitationPath!.Split('/').Last();
        async Task<string?> Opened(string query) => (await Read<PublicInvitationDto>(await desk.Anon.GetAsync(link + query))).RecipientLabel;

        const string everyone = "chú Nguyễn Văn An & cô Trần Thị Hoa";
        Assert.Equal(everyone, await Opened(""));
        Assert.Equal("cô Trần Thị Hoa & chú Nguyễn Văn An", await Opened($"?for={people["Trần Thị Hoa"]}"));
        // A cut-off link, an empty one, and somebody else's id open the same invitation without naming a stranger.
        foreach (var query in new[] { "?for=", "?for=f77a6b8", "?for=abc", $"?for={people["Lê Văn Tám"]}" })
            Assert.Equal(everyone, await Opened(query));
        // The preview the couple sees reads like the invitation.
        var preview = await Read<WordingPreviewDto>(await desk.Owner.PostAsJsonAsync(
            $"/api/weddings/{desk.WeddingId}/invitation-wording/preview", new PreviewWording(pair.Id, null)));
        Assert.Equal((everyone, "chúng cháu"), (preview.RecipientLabel, preview.SenderPronoun));
        Assert.Equal(HttpStatusCode.NotFound, (await desk.Anon.GetAsync("/api/guest-invitations/" + new string('0', 64) + "?for=abc")).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ADietaryNoteTooLongToSaveIsRefusedWithAReason() => Desk("inv-diet", 20, 20, async desk =>
    {
        string Note(int length) => new('a', length);
        async Task<HttpResponseMessage> Create(string name, string? own, string? companion = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, desk.Planning + "/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(name, ExpectedPeople: companion is null ? 1 : 2, Side: "GROOM",
                    Companions: companion is null ? [] : ["Người đi cùng"], DietaryNote: own,
                    MemberDetails: companion is null ? null : [new GuestContactInput("Người đi cùng", DietaryNote: companion)]))
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            return await desk.Owner.SendAsync(request);
        }
        async Task Refused(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("200 ký tự", (await response.Content.ReadFromJsonAsync<JsonElement>()).ToString());
        }

        await Refused(await Create("Quá dài", Note(201)));
        await Refused(await Create("Người đi cùng quá dài", null, Note(201)));
        var guest = await Read<PlanningGuestDto>(await Create("Vừa đủ", Note(200), Note(200)));
        var member = await desk.Db.Set<Guest>().AsNoTracking().SingleAsync(p => p.FullName == "Vừa đủ");
        Assert.Equal(200, member.DietaryNote!.Length);

        UpdateParty Edit(int version, string? note) => new(version, "Vừa đủ", null, "GROOM", GuestGroupKind.OTHER, null, null, null, member.Id, DietaryNote: note);
        var party = $"{desk.Planning}/wedding-guests/{guest.Id}";
        await Refused(await desk.Owner.PutAsJsonAsync(party, Edit(guest.Version, Note(201))));
        await Refused(await desk.Owner.PostAsJsonAsync(party + "/members", new CreatePartyMember(Guid.NewGuid(), "Người mới", DietaryNote: Note(201))));
        // Spaces around the text are not saved, so they do not count.
        await Read<WeddingGuestRowDto>(await desk.Owner.PutAsJsonAsync(party, Edit(guest.Version, "  " + Note(200) + "  ")));
        Assert.Equal(Note(200), await desk.Db.Set<Guest>().Where(p => p.Id == member.Id).Select(p => p.DietaryNote).SingleAsync());
        Assert.False(await desk.Db.Set<Guest>().AnyAsync(p => p.FullName.Contains("quá dài") || p.FullName == "Quá dài" || p.FullName == "Người mới"));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PeopleAGuestAddsWaitForTheHosts() => Desk("inv-extra", 20, 20, async desk =>
    {
        var guest = await desk.Invite("Nguyễn Văn An");
        var an = (await desk.People(guest)).Single();
        await desk.Open();
        var link = "/api/rsvp/" + guest.InvitationPath!.Split('/').Last();
        async Task<int> People() => (await desk.People(guest)).Length;
        async Task<RsvpHubDto> Hub() => await Read<RsvpHubDto>(await desk.Anon.GetAsync(link + "/hub"));

        var asked = new CreateRsvpMembers([new(Guid.NewGuid(), "Bạn Một"), new(Guid.NewGuid(), "Bạn Hai"), new(Guid.NewGuid(), "Bạn Ba")]);
        var added = await Read<List<CreatedRsvpMemberDto>>(await desk.Anon.PostAsJsonAsync(link + "/members/batch", asked));
        // Typing names invites nobody: no person, no place in the plan, nobody to seat.
        Assert.Equal(1, await People());
        Assert.Single((await desk.Owner.GetFromJsonAsync<PlanningSeatingDto>(desk.Seating))!.Places);
        // The form still finds them after a reload, and sending the same request again adds nobody twice.
        Assert.Equal(["Bạn Ba", "Bạn Hai", "Bạn Một", "Nguyễn Văn An"], (await Hub()).KnownCompanions.Select(p => p.FullName).Order(StringComparer.Ordinal));
        Assert.Equal(added, await Read<List<CreatedRsvpMemberDto>>(await desk.Anon.PostAsJsonAsync(link + "/members/batch", asked)));
        Assert.Equal(4, (await Hub()).KnownCompanions.Count);

        RsvpAttendee Reply(Guid id, string decision) => new(null, null, decision, id);
        var sent = await desk.Anon.PostAsJsonAsync($"{link}/receptions/{guest.Id}", new SubmitRsvp(0, "ATTENDING", Attendees:
            [Reply(an, "ATTENDING"), Reply(added[0].Id, "ATTENDING"), Reply(added[1].Id, "MAYBE"), Reply(added[2].Id, "DECLINED")]));
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        Assert.Equal(1, await People());
        // The invited person's own answer counts at once.
        Assert.Equal("ATTENDING", await desk.Db.Set<Guest>().Where(p => p.Id == an).Select(p => p.AttendanceStatus).SingleAsync());

        // The hosts read who is asked for, then decide.
        var request = Assert.Single((await desk.Owner.GetFromJsonAsync<PagedResult<RsvpRequestDto>>(desk.Root + "/rsvps/requests"))!.Items);
        Assert.Equal(["Bạn Một", "Bạn Hai", "Bạn Ba"], request.Change.Attendees!.Skip(1).Select(a => a.FullName));
        Assert.Equal(HttpStatusCode.Forbidden, (await desk.Viewer.PostAsync($"{desk.Root}/rsvps/requests/{request.Id}/approve", null)).StatusCode);
        Assert.False((await desk.Stranger.PostAsync($"{desk.Root}/rsvps/requests/{request.Id}/approve", null)).IsSuccessStatusCode);
        Assert.Equal(1, await People());
        Assert.True((await desk.Owner.PostAsync($"{desk.Root}/rsvps/requests/{request.Id}/approve", null)).IsSuccessStatusCode);

        // The one who said no is not invited; the others keep the id the form knows and get the next places.
        var people = await desk.Db.Set<Guest>().AsNoTracking().Where(p => p.ReceptionInvitationId == guest.Id).OrderBy(p => p.InvitationOrder)
            .Select(p => new { p.Id, p.FullName, p.InvitationOrder, p.AttendanceStatus }).ToListAsync();
        Assert.Equal([(an, "Nguyễn Văn An", 1, "ATTENDING"), (added[0].Id, "Bạn Một", 2, "ATTENDING"), (added[1].Id, "Bạn Hai", 3, "MAYBE")],
            people.Select(p => (p.Id, p.FullName, p.InvitationOrder, p.AttendanceStatus)));
        var rsvp = Assert.Single((await Hub()).Receptions).Rsvp;
        Assert.Equal([1, 2, 3], rsvp.Places.Select(p => p.Position).Order());
        Assert.Equal(["Bạn Ba", "Bạn Hai", "Bạn Một", "Nguyễn Văn An"], (await Hub()).KnownCompanions.Select(p => p.FullName).Order(StringComparer.Ordinal));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task TheInvitedPersonIsNamedInTheRequestAndStaysFirstOnTheInvitation() => Desk("inv-first", 20, 20, async desk =>
    {
        var guest = await desk.Invite("Nguyễn Văn Tú");
        var tu = (await desk.People(guest)).Single();
        await desk.Open();
        var link = "/api/rsvp/" + guest.InvitationPath!.Split('/').Last();
        // The form sends a name only for people the invitation does not know yet.
        var sent = await desk.Anon.PostAsJsonAsync($"{link}/receptions/{guest.Id}", new SubmitRsvp(0, "ATTENDING", Attendees:
            [new(tu, null, "ATTENDING", tu), new(null, "Bạn Hai", "ATTENDING"), new(null, "An", "MAYBE")]));
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);

        // Both places where the hosts decide show who is who.
        string?[] everyone = ["Nguyễn Văn Tú", "Bạn Hai", "An"];
        var request = Assert.Single((await desk.Owner.GetFromJsonAsync<PagedResult<RsvpRequestDto>>(desk.Root + "/rsvps/requests"))!.Items);
        Assert.Equal(everyone, request.Change.Attendees!.Select(a => a.FullName));
        var detail = (await desk.Owner.GetFromJsonAsync<RsvpDto>($"{desk.Root}/rsvps/{guest.Id}"))!.PendingRequest!;
        Assert.Equal(everyone, detail.Change.Attendees!.Select(a => a.FullName));
        Assert.Equal(["Bạn Hai", "An"], detail.ExtraAttendees!.Select(a => a.FullName));
        Assert.Equal("Nguyễn Văn Tú", request.RecipientName);

        Assert.True((await desk.Owner.PostAsync($"{desk.Root}/rsvps/requests/{request.Id}/approve", null)).IsSuccessStatusCode);
        Assert.Equal("Nguyễn Văn Tú & Bạn Hai & An", (await Read<RsvpHubDto>(await desk.Anon.GetAsync(link + "/hub"))).RecipientName);
        Assert.Equal("Nguyễn Văn Tú & Bạn Hai & An",
            Assert.Single((await desk.Owner.GetFromJsonAsync<PlanningGuestPage>($"{desk.Planning}/guests"))!.Items).RecipientName);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task TheHostsSeeWhoIsExtraWhateverOrderTheAnswerCameIn() => Desk("inv-who", 20, 20, async desk =>
    {
        var guest = await desk.Invite("Nguyễn Văn An");
        var an = (await desk.People(guest)).Single();
        await desk.Open();
        var sent = await desk.Anon.PostAsJsonAsync($"/api/rsvp/{guest.InvitationPath!.Split('/').Last()}/receptions/{guest.Id}", new SubmitRsvp(0, "ATTENDING", Attendees:
            [new(null, "Bạn Hai", "ATTENDING"), new(an, null, "ATTENDING", an), new(null, "Bạn Ba", "DECLINED")]));
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);

        // The list of requests and the detail name the same extra person: not An, who is invited, nor the one who is not coming.
        var listed = Assert.Single((await desk.Owner.GetFromJsonAsync<PagedResult<RsvpRequestDto>>(desk.Root + "/rsvps/requests"))!.Items);
        Assert.Equal("Bạn Hai", Assert.Single(listed.ExtraAttendees!).FullName);
        var detail = (await desk.Owner.GetFromJsonAsync<RsvpDto>($"{desk.Root}/rsvps/{guest.Id}"))!.PendingRequest!;
        Assert.Equal("Bạn Hai", Assert.Single(detail.ExtraAttendees!).FullName);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ARequestCanStillBeApprovedAfterSomeoneInItWasRemoved() => Desk("inv-gone", 20, 20, async desk =>
    {
        var (pair, alone) = (await desk.Invite("Tú", "Lan"), await desk.Invite("Hoa", "Bình"));
        await desk.Open();
        var rec = await desk.Reception();
        await Read<ReceptionDto>(await desk.Owner.PutAsJsonAsync(desk.Root + "/rsvp-window", new SetReceptionRsvp(rec.Version, rec.RsvpOpensAt, null, true)));
        async Task<RsvpRequestDto> Ask(PlanningGuestDto guest, params Guid[] coming)
        {
            var sent = await desk.Anon.PostAsJsonAsync($"/api/rsvp/{guest.InvitationPath!.Split('/').Last()}/receptions/{guest.Id}",
                new SubmitRsvp(0, "ATTENDING", Attendees: coming.Select(id => new RsvpAttendee(id, null, "ATTENDING", id)).ToArray()));
            Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
            return await Request(guest);
        }
        async Task<RsvpRequestDto> Request(PlanningGuestDto guest) => (await desk.Owner.GetFromJsonAsync<PagedResult<RsvpRequestDto>>(desk.Root + "/rsvps/requests"))!.Items.Single(r => r.GuestId == guest.Id);
        async Task Remove(PlanningGuestDto guest, Guid person)
        {
            var version = (await desk.Owner.GetFromJsonAsync<PlanningGuestPage>($"{desk.Planning}/guests"))!.Items.Single(g => g.Id == guest.Id).Version;
            var removed = await desk.Owner.PutAsJsonAsync($"{desk.Planning}/wedding-guests/{guest.Id}/member-reception",
                new ToggleMemberReception(person.ToString(), desk.ReceptionId, false, null, version));
            Assert.True(removed.IsSuccessStatusCode, await removed.Content.ReadAsStringAsync());
        }

        var two = await desk.People(pair);
        await Ask(pair, two);
        await Remove(pair, two[1]);
        // The hosts read and approve what is left; the person they removed does not come back.
        var request = await Request(pair);
        Assert.Equal((1, "Tú"), (request.Change.PartySize, Assert.Single(request.Change.Attendees!).FullName));
        var approved = await Read<RsvpDto>(await desk.Owner.PostAsync($"{desk.Root}/rsvps/requests/{request.Id}/approve", null));
        Assert.Equal(("ATTENDING", 1), (approved.Status, approved.PartySize));
        Assert.Equal(two[..1], await desk.People(pair));

        // Nobody in the request is invited any more: approving must not turn the others' answer into a refusal.
        var others = await desk.People(alone);
        request = await Ask(alone, others[1]);
        await Remove(alone, others[1]);
        await Refused(await desk.Owner.PostAsync($"{desk.Root}/rsvps/requests/{request.Id}/approve", null), "REQUEST_PEOPLE_REMOVED");
        Assert.Equal("PENDING", await desk.Db.Set<Guest>().Where(p => p.Id == others[0]).Select(p => p.AttendanceStatus).SingleAsync());
        Assert.True((await desk.Owner.PostAsync($"{desk.Root}/rsvps/requests/{request.Id}/reject", null)).IsSuccessStatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GroupsAreListedAndRecognisedByTheirPeople() => Desk("inv-group", 20, 20, async desk =>
    {
        var pair = await desk.Invite("Tú", "An");
        await desk.Invite("Minh");
        // Listed under the name the label starts with.
        Assert.Equal(["Minh", "Tú & An"], (await desk.Owner.GetFromJsonAsync<PlanningGuestPage>($"{desk.Planning}/guests"))!.Items.Select(g => g.RecipientName));

        var other = await Read<ReceptionDto>(await desk.Owner.PostAsJsonAsync($"/api/weddings/{desk.WeddingId}/receptions", new { name = "Tiệc nhà gái", maxCapacity = 20 }));
        var target = $"/api/weddings/{desk.WeddingId}/receptions/{other.Id}/guest-planning";
        async Task<Guid> Create(params string[] names)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, target + "/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest(names[0], ExpectedPeople: names.Length, Companions: names[1..])) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return (await Read<PlanningGuestDto>(await desk.Owner.SendAsync(request))).Id;
        }
        async Task Phone(Guid invitation, string name) => Assert.Equal(1, await desk.Db.Set<Guest>().IgnoreQueryFilters()
            .Where(p => p.ReceptionInvitationId == invitation && p.FullName == name).ExecuteUpdateAsync(s => s.SetProperty(p => p.Phone, "0912345678")));
        async Task<string> Status() => (await Read<PlanningImportPreview>(await desk.Owner.PostAsJsonAsync(target + "/imports/check",
            new PlanningImport([new PlanningRow(2, "Tú", Phone: "0912345678", ExpectedPeople: 2,
                Members: [new PlanningImportMember(3, "An", Phone: "0912345678")])])))).Rows.Single().Status;

        await Phone(pair.Id, "Tú");
        var family = await Create("Chi", "An");
        await Phone(family, "Chi");
        Assert.Equal("WARNING", await Status()); // same phone, other people
        await Phone(await Create("An", "Tú"), "An");
        Assert.Equal("NEED_DECISION", await Status()); // the same two people, the other one named first
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PeopleWhoShareAnHonorificAreThankedWithIt() => Desk("inv-elders", 20, 20, async desk =>
    {
        async Task<string> Thanks(params (string Name, string? Honorific)[] people)
        {
            var names = people.Select(p => p.Name).ToArray();
            var guest = await desk.Invite(names);
            var ids = await desk.People(guest);
            foreach (var (id, honorific) in ids.Zip(people, (id, p) => (id, p.Honorific)))
                await desk.Db.Set<Guest>().Where(p => p.Id == id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Honorific, honorific));
            await desk.Answer(guest, "ATTENDING", ids.Zip(names, (id, name) => (id, name, "ATTENDING")).ToArray());
            var listed = (await desk.Owner.GetFromJsonAsync<PlanningGuestPage>($"{desk.Planning}/guests"))!.Items.Single(g => g.Id == guest.Id);
            return $"{listed.Honorific}|{(await desk.Owner.GetFromJsonAsync<RsvpDto>($"{desk.Root}/rsvps/{guest.Id}"))!.ThankYouMessage}";
        }
        Assert.StartsWith("Bác|Cảm ơn bác ", await Thanks(("Sơn", "Bác"), ("Mai", "Bác")));
        // One of the two is not "Bác": the neutral wording.
        Assert.StartsWith("|Cảm ơn bạn ", await Thanks(("Hùng", "Bác"), ("Nam", "Em")));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AddedPeopleOnlyWorkOnTheirOwnInvitationAndWithinTheLimits() => Desk("inv-extra-limit", 20, 20, async desk =>
    {
        var (first, second) = (await desk.Invite("Nguyễn Văn An"), await desk.Invite("Lê Thị Bình"));
        var an = (await desk.People(first)).Single();
        await desk.Open();
        string Link(PlanningGuestDto guest) => "/api/rsvp/" + guest.InvitationPath!.Split('/').Last();
        var stolen = await Read<RsvpMemberDto>(await desk.Anon.PostAsJsonAsync(Link(second) + "/members", new CreateRsvpMember(Guid.NewGuid(), "Bạn Của Bình")));
        foreach (var id in new[] { stolen.Id, Guid.NewGuid() })
            await Refused(await desk.Anon.PostAsJsonAsync($"{Link(first)}/receptions/{first.Id}",
                new SubmitRsvp(0, "ATTENDING", Attendees: [new(null, null, "ATTENDING", an), new(null, "Tên Giả", "ATTENDING", id)])), "RSVP_INVALID_PARTICIPANT");
        Assert.Null((await Read<RsvpHubDto>(await desk.Anon.GetAsync(Link(first) + "/hub"))).Receptions[0].Rsvp.SubmittedAt);

        // Names waiting for an answer count towards the size of the party, so the form cannot be filled without end.
        CreateRsvpMembers Names(int count) => new(Enumerable.Range(1, count).Select(i => new CreateRsvpMember(Guid.NewGuid(), $"Bạn {i}")).ToArray());
        var room = WeddingRsvpSettings.MaxPartySize - 1;
        await Refused(await desk.Anon.PostAsJsonAsync(Link(first) + "/members/batch", Names(room + 1)), "PARTY_MEMBER_LIMIT_REACHED");
        Assert.True((await desk.Anon.PostAsJsonAsync(Link(first) + "/members/batch", Names(room))).IsSuccessStatusCode);
        await Refused(await desk.Anon.PostAsJsonAsync(Link(first) + "/members", new CreateRsvpMember(Guid.NewGuid(), "Quá Hạn Mức")), "PARTY_MEMBER_LIMIT_REACHED");
        Assert.Equal(2, await desk.Db.Set<Guest>().CountAsync(p => p.WeddingId == desk.WeddingId));

        // A reception that takes no extra people still saves the invited person's answer and refuses the others.
        var rec = await desk.Reception();
        await Read<ReceptionDto>(await desk.Owner.PutAsJsonAsync(desk.Root + "/rsvp-window",
            new SetReceptionRsvp(rec.Version, rec.RsvpOpensAt, null, false, AllowAdditionalGuestRequests: false)));
        await Refused(await desk.Anon.PostAsJsonAsync($"{Link(second)}/receptions/{second.Id}", new SubmitRsvp(0, "ATTENDING", Attendees:
            [new(null, null, "ATTENDING", (await desk.People(second)).Single()), new(null, null, "ATTENDING", stolen.Id)])), "RSVP_EXTRA_PEOPLE");
        Assert.Equal(2, await desk.Db.Set<Guest>().CountAsync(p => p.WeddingId == desk.WeddingId));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PeopleSavedWithoutAPlaceNumberAreNumberedAfterTheOthers() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.GetService<IMigrator>().MigrateAsync("20261227080635_AddSeatingTableEmergencyReserveFields");
        var owner = Guid.NewGuid();
        var wedding = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inviteme.users (id,email,full_name) VALUES ({owner}, 'numbers@example.test', 'Owner');
            INSERT INTO inviteme.weddings (id,owner_user_id,title,slug) VALUES ({wedding}, {owner}, 'Numbers', 'numbers');
            """);
        var invitations = await PlanningTestData.Guests(db, wedding, "PENDING", "An", "Bình", "Chi");
        PlanningTestData.AddNamedMembers(db, invitations[0], 4, "PENDING");
        await db.SaveChangesAsync();
        // An: two people the guest added have no number, one of them was removed later. Chi: the only person has none.
        var added = await db.Set<Guest>().Where(p => p.ReceptionInvitationId == invitations[0].Id && p.InvitationOrder > 2).ToListAsync();
        foreach (var person in added) person.InvitationOrder = 0;
        var removed = new Guest { Id = Guid.NewGuid(), WeddingId = wedding, ReceptionInvitationId = invitations[0].Id, FullName = "Đã xóa", ArchivedAt = DateTimeOffset.UtcNow };
        db.Add(removed);
        (await db.Set<Guest>().SingleAsync(p => p.ReceptionInvitationId == invitations[2].Id)).InvitationOrder = 0;
        await db.SaveChangesAsync();

        await db.Database.MigrateAsync();

        db.ChangeTracker.Clear();
        async Task<int[]> Numbers(int index) => await db.Set<Guest>().AsNoTracking()
            .Where(p => p.ReceptionInvitationId == invitations[index].Id && p.ArchivedAt == null).Select(p => p.InvitationOrder).Order().ToArrayAsync();
        Assert.Equal(new[] { 1, 2, 3, 4 }, await Numbers(0));
        Assert.Equal(new[] { 1 }, await Numbers(1));
        Assert.Equal(new[] { 1 }, await Numbers(2));
        Assert.Equal(0, await db.Set<Guest>().Where(p => p.Id == removed.Id).Select(p => p.InvitationOrder).SingleAsync());
        Assert.False(db.Database.HasPendingModelChanges());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task RemindersAreOnlyOfferedWhileTheReceptionTakesAnswers() => Desk("inv-remind", 20, 20, async desk =>
    {
        await desk.Invite("Nguyễn Văn An");
        async Task<string> Reason() => Assert.Single((await desk.Owner.GetFromJsonAsync<RsvpReminderPreviewDto>(desk.Root + "/rsvps/reminders/preview"))!.Skipped).Reason;
        Assert.Equal(RsvpReminderRules.Locked, await Reason());
        await desk.Open();
        Assert.Equal(RsvpReminderRules.NoEmail, await Reason());
        var rec = await desk.Reception();
        await Read<ReceptionDto>(await desk.Owner.PutAsJsonAsync(desk.Root + "/rsvp-window", new SetReceptionRsvp(rec.Version, rec.RsvpOpensAt, null, true)));
        Assert.Equal(RsvpReminderRules.Locked, await Reason());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ThankYouLettersKeepTheReceptionAndItsWording() => Desk("inv-thanks", 20, 20, async desk =>
    {
        var guest = await desk.Invite("Nguyễn Văn An");
        await desk.Db.Set<Guest>().Where(p => p.ReceptionInvitationId == guest.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Honorific, "Bác"));
        var recipients = await desk.Owner.GetFromJsonAsync<PlanningGuestPage>($"/api/weddings/{desk.WeddingId}/ai/thank-you-messages/recipients");
        Assert.Equal(desk.ReceptionId, Assert.Single(recipients!.Items).ReceptionId);

        async Task<string> Couple()
        {
            await using var scope = desk.Services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<IThankYouGuestReader>().PreviewAsync(desk.WeddingId, guest.Id, null, default))!.Voice.CouplePronoun;
        }
        Assert.Equal("chúng cháu", await Couple());
        var own = InvitationWording.Defaults().Select(p => p.Honorifics.Contains("Bác") ? p with { SenderPronoun = "hai con" } : p).ToArray();
        var saved = await desk.Owner.PutAsJsonAsync(desk.Root + "/invitation-wording", new SaveWordingSettings(0, own));
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        Assert.Equal("hai con", await Couple());
    });
}
