using Avocado.Server.Data;
using Avocado.Server.Features.Billings;
using Avocado.Server.Features.Billings.ValueObjects;
using Avocado.Server.Features.Matters;
using Avocado.Server.Features.Contacts.Enums;
using Avocado.Server.Features.Dashboards.ValueObjects;
using Avocado.Server.Features.Deadlines;
using Microsoft.EntityFrameworkCore;

namespace Avocado.Server.Features.Dashboards.Endpoints;

/// <summary>
/// The accueil: what falls due, what has been earned and not billed, and where she left off.
/// <para>
/// Nothing about backups. The design's status bar and stale-backup banner are out of v1, the vault
/// knows its own backup history and that surface can be added later without touching this.
/// </para>
/// </summary>
public static class GetDashboard
{
    private const int RecentMatterCount = 8;
    private const int AgeingDays = 60;

    public static async Task<IResult> HandleAsync(
        AvocadoDbContext database,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var horizon = today.AddDays(DeadlineUrgencyRule.UpcomingDays);

        var openDeadlines = database.Deadlines
            .AsNoTracking()
            .Where(deadline => !deadline.IsDone && deadline.Matter!.ClosedOn == null);

        var deadlines = await openDeadlines
            .Where(deadline => deadline.Date <= horizon)
            .OrderBy(deadline => deadline.Date)
            .Select(deadline => new DashboardDeadline(
                deadline.Id,
                deadline.MatterId,
                deadline.Matter!.Reference,
                deadline.Matter.Name,
                ClientNameOf(deadline.Matter),
                deadline.Label,
                deadline.Date,
                deadline.Time,
                default))
            .ToListAsync(cancellationToken);

        var nextBeyond = await openDeadlines
            .Where(deadline => deadline.Date > horizon)
            .OrderBy(deadline => deadline.Date)
            .Select(deadline => (DateOnly?)deadline.Date)
            .FirstOrDefaultAsync(cancellationToken);

        var unbilled = await ComputeUnbilledAsync(database, today, cancellationToken);

        // « Touché » is every kind of work, not only the journal: an afternoon spent entering time
        // and recording a provision has to bring its dossier to the top. The five timestamps come
        // back as separate columns and are combined in memory, see MatterTouch.
        var touched = await database.Matters
            .AsNoTracking()
            .Where(matter => matter.ClosedOn == null)
            .Select(matter => new
            {
                matter.Id,
                matter.Reference,
                matter.Name,
                ClientName = ClientNameOf(matter),
                matter.LastViewedAt,
                Last = database.Activities
                    .Where(activity => activity.MatterId == matter.Id)
                    .OrderByDescending(activity => activity.OccurredAt)
                    .Select(activity => new
                    {
                        activity.Type,
                        activity.OccurredAt,
                        Summary = activity.Subject ?? activity.Body,
                    })
                    .FirstOrDefault(),
                LastDocumentAt = (DateTimeOffset?)null,
                LastTimeEntryAt = database.TimeEntries
                    .Where(entry => entry.MatterId == matter.Id)
                    .Max(entry => (DateTimeOffset?)entry.CreatedAt),
                LastInvoiceAt = database.Invoices
                    .Where(invoice => invoice.MatterId == matter.Id)
                    .Max(invoice => (DateTimeOffset?)invoice.CreatedAt),
                LastMovementAt = database.LedgerEntries
                    .Where(entry => entry.MatterId == matter.Id)
                    .Max(entry => (DateTimeOffset?)entry.CreatedAt),
            })
            .ToListAsync(cancellationToken);

        var recent = touched
            .Select(matter => new
            {
                matter.Id,
                matter.Reference,
                matter.Name,
                matter.ClientName,
                matter.Last,
                // « Dossiers consultés » : when she last opened the fiche. For one she has not
                // opened since views were recorded, the latest work on it is the best guess there
                // is, so the list is never empty on the day this ships and fills in as she works.
                matter.LastViewedAt,
                TouchedAt = matter.LastViewedAt ?? MatterTouch.Latest(
                    matter.Last == null ? null : matter.Last.OccurredAt,
                    matter.LastDocumentAt,
                    matter.LastTimeEntryAt,
                    matter.LastInvoiceAt,
                    matter.LastMovementAt),
            })
            .Where(matter => matter.TouchedAt != null)
            // Anything she has opened outranks anything she has not, whatever the dates say.
            // Otherwise an import, which touches every dossier in the cabinet within the same
            // second, buries the three fiches she actually worked in this morning, and that is the
            // complaint this list exists to answer.
            .OrderByDescending(matter => matter.LastViewedAt != null)
            .ThenByDescending(matter => matter.TouchedAt)
            .Take(RecentMatterCount)
            .ToList();

        // Every facture ever issued, HT, with its date. Historical imports included: an invoice she
        // sent under her previous software is still turnover, and a chiffre d'affaires that quietly
        // omitted the first years would be worse than no figure at all.
        var invoiced = await database.Invoices
            .AsNoTracking()
            .Select(invoice => new { invoice.Date, invoice.AmountExclVatCents })
            .ToListAsync(cancellationToken);

        var settings = await database.PracticeSettings
            .AsNoTracking()
            .ToDictionaryAsync(setting => setting.Key, setting => setting.Value, cancellationToken);

        var exercices = Exercices.Build(
            [.. invoiced.Select(invoice => (invoice.Date, invoice.AmountExclVatCents))],
            Exercices.StartFrom(settings),
            today);

        var summary = new DashboardSummary(
            today,
            await database.Matters.CountAsync(matter => matter.ClosedOn == null, cancellationToken),
            await database.Contacts.CountAsync(cancellationToken),
            deadlines.Count(deadline => deadline.Date >= today &&
                                        deadline.Date <= today.AddDays(DeadlineUrgencyRule.ThisWeekDays)),
            [.. deadlines.Select(deadline => deadline with
            {
                Urgency = DeadlineUrgencyRule.For(deadline.Date, today),
            })],
            nextBeyond,
            unbilled,
            // A dossier touched only by time entries has no journal line to summarise, and the row
            // says so rather than inventing one.
            [.. recent.Select(matter => new DashboardRecentMatter(
                matter.Id,
                matter.Reference,
                matter.Name,
                matter.ClientName,
                matter.Last?.Type,
                matter.Last?.Summary,
                matter.TouchedAt))],
            await HonorairesQuery.ForPracticeAsync(database, today, cancellationToken),
            exercices);

        return Results.Ok(summary);
    }

    /// <summary>
    /// « Reste à facturer », the only large number in the application, and the most forgotten thing in
    /// a solo practice. Per matter it is <see cref="BillingSummary.LeftToBill"/>, the fiche's own
    /// function rather than a copy of it.
    ///
    /// <para>It used to be its own arithmetic and disagreed with the fiche twice over: it counted
    /// hours already attached to a facture, and subtracted every facture rather than the hand-recorded
    /// ones. A dossier repris de Gestisoft with 8 974 € of history came out at − 8 794 € and, being
    /// negative, was dropped from the list entirely: not a wrong number on screen but a dossier that
    /// silently stopped appearing among the ones with work to bill.</para>
    ///
    /// <para>Matters already square, or in credit, are still left out so the rows sum exactly to the
    /// headline.</para>
    /// </summary>
    private static async Task<DashboardUnbilled> ComputeUnbilledAsync(
        AvocadoDbContext database,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        var ageingCutoff = today.AddDays(-AgeingDays);

        // One pass over billable time for open matters. A solo practice has thousands of entries at
        // most, so this stays well inside what is reasonable to materialise.
        var entries = await database.TimeEntries
            .AsNoTracking()
            // Not the hours already attached to a facture: issuing it is what took them out of the
            // unbilled total, and the fiche has excluded them all along.
            .Where(entry => entry.IsBillable && entry.InvoiceId == null && entry.Matter!.ClosedOn == null)
            .Select(entry => new
            {
                entry.MatterId,
                MatterName = entry.Matter!.Name,
                entry.DurationMinutes,
                entry.Date,
                entry.CreatedAt,
                RateCents = entry.HourlyRateCentsOverride ?? entry.Matter.HourlyRateCents,
            })
            .ToListAsync(cancellationToken);

        // A provision is cash and no longer comes off what is still to bill, so the ledger is not
        // read here at all. What remains per dossier is its forfait, what has gone out on it, and the
        // factures that predate factures taking their lines.
        var invoices = await database.Invoices
            .AsNoTracking()
            .Where(invoice => invoice.Matter!.ClosedOn == null)
            .Select(invoice => new
            {
                invoice.MatterId,
                invoice.AmountExclVatCents,
                invoice.BilledTimeCents,
                invoice.IsAbandon,
                invoice.DeductsWithoutLines,
                invoice.CreatedAt,
            })
            .ToListAsync(cancellationToken);

        // An abandon is read for one thing only: it settles the dossier's time as a facture does,
        // which is where a legacy deduction stops. It is not turnover and joins no sum below.
        var settledAtByMatter = invoices
            .GroupBy(invoice => invoice.MatterId)
            .ToDictionary(
                group => group.Key,
                group => BillingSummary.LastSettledAt(
                    group.Select(invoice => (invoice.BilledTimeCents, invoice.CreatedAt))));

        invoices = [.. invoices.Where(invoice => !invoice.IsAbandon)];

        var invoicedByMatter = invoices
            .GroupBy(invoice => invoice.MatterId)
            .ToDictionary(group => group.Key, group => group.Sum(invoice => invoice.AmountExclVatCents));

        var legacyByMatter = invoices
            .Where(invoice => invoice.DeductsWithoutLines)
            .GroupBy(invoice => invoice.MatterId)
            .ToDictionary(group => group.Key, group => group.Sum(invoice => invoice.AmountExclVatCents));

        var forfaitByMatter = await database.Matters
            .AsNoTracking()
            .Where(matter => matter.ClosedOn == null && matter.FixedFeeCents != null)
            .ToDictionaryAsync(matter => matter.Id, matter => matter.FixedFeeCents!.Value, cancellationToken);

        var perMatter = entries
            .GroupBy(entry => new { entry.MatterId, entry.MatterName })
            .Select(group =>
            {
                var unbilledCents = group.Sum(entry => entry.RateCents * entry.DurationMinutes / 60);

                var forfait = forfaitByMatter.TryGetValue(group.Key.MatterId, out var agreed)
                    ? (long?)agreed
                    : null;

                return new
                {
                    group.Key.MatterId,
                    group.Key.MatterName,
                    IsFixedFee = forfait is not null,
                    Minutes = group.Sum(entry => entry.DurationMinutes),
                    // The fiche's own function, not a copy of it. The accueil has disagreed with the
                    // fiche twice already, both times because this arithmetic was written out again.
                    LeftToBillCents = BillingSummary.LeftToBill(
                        unbilledCents,
                        invoicedByMatter.GetValueOrDefault(group.Key.MatterId),
                        BillingSummary.LegacyDeduction(
                            group.Select(entry =>
                                (entry.CreatedAt, entry.RateCents * entry.DurationMinutes / 60)),
                            legacyByMatter.GetValueOrDefault(group.Key.MatterId),
                            settledAtByMatter.GetValueOrDefault(group.Key.MatterId)),
                        forfait),
                    AgedCents = group
                        .Where(entry => entry.Date < ageingCutoff)
                        .Sum(entry => entry.RateCents * entry.DurationMinutes / 60),
                };
            })
            .Where(matter => matter.LeftToBillCents > 0)
            .OrderByDescending(matter => matter.LeftToBillCents)
            .ToList();

        // Hours and ageing describe the dossiers billed at the hour. At a forfait the price was
        // agreed in advance, so its hours are neither behind the total nor late.
        var hourly = perMatter.Where(matter => !matter.IsFixedFee).ToList();

        return new DashboardUnbilled(
            perMatter.Sum(matter => matter.LeftToBillCents),
            hourly.Sum(matter => matter.Minutes),
            perMatter.Count,
            hourly.Sum(matter => matter.AgedCents),
            [.. perMatter.Select(matter => new DashboardUnbilledMatter(
                matter.MatterId, matter.MatterName, matter.Minutes, matter.LeftToBillCents, matter.IsFixedFee))]);
    }

    /// <summary>One client, deliberately, the first by creation order.</summary>
    private static string? ClientNameOf(Matters.Matter matter) => matter.Parties
        .Where(party => party.IsClient)
        .OrderBy(party => party.Id)
        .Select(party => party.Contact!.Type == ContactType.Organisation
            ? party.Contact!.LegalName
            : (party.Contact!.FirstName + " " + party.Contact!.LastName).Trim())
        .FirstOrDefault();
}
