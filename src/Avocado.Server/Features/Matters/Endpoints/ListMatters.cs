using Avocado.Server.Data;
using Avocado.Server.Features.Deadlines;
using Avocado.Server.Features.Deadlines.Enums;
using Avocado.Server.Features.Matters.Endpoints.Dtos;
using Avocado.Server.Features.Matters.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Avocado.Server.Features.Matters.Endpoints;

public static class ListMatters
{
    public static async Task<IResult> HandleAsync(
        AvocadoDbContext database,
        TimeProvider clock,
        string? search,
        MatterStatusFilter status = MatterStatusFilter.Open,
        [FromQuery(Name = "deadline")] MatterDeadlineFilter[]? deadlineFilters = null,
        Guid? clientId = null,
        MatterSort sort = MatterSort.NextDeadline,
        bool descending = false,
        int skip = 0,
        int take = 40,
        CancellationToken cancellationToken = default)
    {
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var query = database.Matters.AsNoTracking();

        query = status switch
        {
            MatterStatusFilter.Open => query.Where(matter => matter.ClosedOn == null),
            MatterStatusFilter.Closed => query.Where(matter => matter.ClosedOn != null),
            _ => query,
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            // The scope the empty state promises: nom, référence, client, n° RG, description.
            var pattern = $"%{search.Trim()}%";
            query = query.Where(matter =>
                EF.Functions.Like(matter.Name, pattern) ||
                EF.Functions.Like(matter.Reference, pattern) ||
                EF.Functions.Like(matter.CourtCaseNumber ?? string.Empty, pattern) ||
                EF.Functions.Like(matter.Description ?? string.Empty, pattern) ||
                matter.Parties.Any(party =>
                    EF.Functions.Like(party.Contact!.LegalName ?? string.Empty, pattern) ||
                    EF.Functions.Like(party.Contact!.LastName ?? string.Empty, pattern)));
        }

        if (clientId is { } client)
        {
            query = query.Where(matter =>
                matter.Parties.Any(party => party.IsClient && party.ContactId == client));
        }

        query = ApplyDeadlineFilters(query, database, today, deadlineFilters);

        var total = await query.CountAsync(cancellationToken);

        // Order and page on the entity query, then project. EF cannot translate an ORDER BY over a
        // record constructed in a Select, and the page is only 40 rows, so the per-row subqueries run
        // for those 40 rather than for all 418.
        // Favourites first, then the chosen sort. Pinning is the point of a favourite: a favourite
        // that sorts by date like everything else is only a decoration.
        var projected = Order(query, database, sort, descending)
            .Skip(skip)
            .Take(Math.Clamp(take, 1, 200))
            .Select(matter => new MatterRow(
            matter.Id,
            matter.Reference,
            matter.Name,
            matter.Parties
                .Where(party => party.IsClient)
                .OrderBy(party => party.Id)
                .Select(party => party.Contact!.Type == Contacts.Enums.ContactType.Organisation
                    ? party.Contact!.LegalName
                    : (party.Contact!.FirstName + " " + party.Contact!.LastName).Trim())
                .FirstOrDefault(),
            matter.CourtCaseNumber,
            matter.Classification,
            matter.ClosedOn == null,
            matter.IsFavourite,
            matter.ClosedOn == null
                ? database.Deadlines
                    .Where(deadline => deadline.MatterId == matter.Id && !deadline.IsDone)
                    .OrderBy(deadline => deadline.Date)
                    .Select(deadline => (DateOnly?)deadline.Date)
                    .FirstOrDefault()
                : null,
            matter.ClosedOn == null
                ? database.Deadlines
                    .Where(deadline => deadline.MatterId == matter.Id && !deadline.IsDone)
                    .OrderBy(deadline => deadline.Date)
                    .Select(deadline => deadline.Time)
                    .FirstOrDefault()
                : null,
            null,
            database.Activities
                .Where(activity => activity.MatterId == matter.Id)
                .OrderByDescending(activity => activity.OccurredAt)
                .Select(activity => (DateTimeOffset?)activity.OccurredAt)
                .FirstOrDefault(),
            // Not read from the folder: this is a list of every dossier, and walking a folder each
            // would be hundreds of directory scans to date one column.
            null,
            database.TimeEntries
                .Where(entry => entry.MatterId == matter.Id)
                .Max(entry => (DateTimeOffset?)entry.CreatedAt),
            database.Invoices
                .Where(invoice => invoice.MatterId == matter.Id)
                .Max(invoice => (DateTimeOffset?)invoice.CreatedAt),
            database.LedgerEntries
                .Where(entry => entry.MatterId == matter.Id)
                .Max(entry => (DateTimeOffset?)entry.CreatedAt)));

        var rows = await projected.ToListAsync(cancellationToken);

        // Urgency and the combined recency are domain rules, not SQL expressions, both applied once
        // the rows are in memory.
        var items = rows
            .Select(row => row.Item with
            {
                NextDeadlineUrgency = row.Item.NextDeadlineDate is { } date
                    ? DeadlineUrgencyRule.For(date, today)
                    : null,
                LastActivityAt = MatterTouch.Latest(
                    row.LastActivityAt, row.LastDocumentAt, row.LastTimeEntryAt,
                    row.LastInvoiceAt, row.LastMovementAt),
            })
            .ToList();

        return Results.Ok(new MatterListPage(items, total));
    }

    /// <summary>
    /// The five timestamps that make up « touché », alongside the row itself. They are separate
    /// columns because SQLite cannot take the max of five correlated subqueries in one expression.
    /// </summary>
    private sealed record MatterRow(
        Guid Id,
        string Reference,
        string Name,
        string? ClientName,
        string? CourtCaseNumber,
        string? Classification,
        bool IsOpen,
        bool IsFavourite,
        DateOnly? NextDeadlineDate,
        TimeOnly? NextDeadlineTime,
        DeadlineUrgency? NextDeadlineUrgency,
        DateTimeOffset? LastActivityAt,
        DateTimeOffset? LastDocumentAt,
        DateTimeOffset? LastTimeEntryAt,
        DateTimeOffset? LastInvoiceAt,
        DateTimeOffset? LastMovementAt)
    {
        public MatterListItem Item => new(
            Id, Reference, Name, ClientName, CourtCaseNumber, Classification,
            IsOpen, IsFavourite, NextDeadlineDate, NextDeadlineTime, NextDeadlineUrgency, LastActivityAt);
    }

    private static IQueryable<Matter> ApplyDeadlineFilters(
        IQueryable<Matter> query,
        AvocadoDbContext database,
        DateOnly today,
        MatterDeadlineFilter[]? filters)
    {
        if (filters is null || filters.Length == 0)
        {
            return query;
        }

        // Checked boxes are a union: "dépassée OR dans les 7 jours" widens, it does not intersect.
        var wanted = filters.Distinct().ToArray();

        return query.Where(matter =>
            (wanted.Contains(MatterDeadlineFilter.None) &&
             !database.Deadlines.Any(d => d.MatterId == matter.Id && !d.IsDone)) ||
            (wanted.Contains(MatterDeadlineFilter.Overdue) &&
             database.Deadlines.Any(d => d.MatterId == matter.Id && !d.IsDone && d.Date < today)) ||
            (wanted.Contains(MatterDeadlineFilter.WithinSevenDays) &&
             database.Deadlines.Any(d => d.MatterId == matter.Id && !d.IsDone &&
                                         d.Date >= today && d.Date <= today.AddDays(7))) ||
            (wanted.Contains(MatterDeadlineFilter.WithinThirtyDays) &&
             database.Deadlines.Any(d => d.MatterId == matter.Id && !d.IsDone &&
                                         d.Date >= today && d.Date <= today.AddDays(30))));
    }

    /// <summary>
    /// Favourites first, in SQL and not only within the page: a favourite that falls on the second
    /// page of forty is not pinned at all. Then the chosen sort.
    ///
    /// <para>NOCASE on the text columns, because SQLite compares bytes otherwise and « dupont » would
    /// sort after « ZOLA ». It folds ASCII only; the window finishes the job for accented initials
    /// with a French collator, which SQLite does not have.</para>
    /// </summary>
    private static IQueryable<Matter> Order(
        IQueryable<Matter> query,
        AvocadoDbContext database,
        MatterSort sort,
        bool descending)
    {
        var pinned = query.OrderByDescending(matter => matter.IsFavourite);

        return (sort, descending) switch
        {
            (MatterSort.Reference, false) => pinned
                .ThenBy(matter => EF.Functions.Collate(matter.Reference, "NOCASE")),
            (MatterSort.Reference, true) => pinned
                .ThenByDescending(matter => EF.Functions.Collate(matter.Reference, "NOCASE")),

            (MatterSort.Name, false) => pinned
                .ThenBy(matter => EF.Functions.Collate(matter.Name, "NOCASE")),
            (MatterSort.Name, true) => pinned
                .ThenByDescending(matter => EF.Functions.Collate(matter.Name, "NOCASE")),

            // A dossier with no client sorts last either way, for the reason given below for a
            // dossier with no échéance.
            (MatterSort.Client, false) => pinned
                .ThenBy(matter => !matter.Parties.Any(party => party.IsClient))
                .ThenBy(matter => EF.Functions.Collate(
                    matter.Parties
                        .Where(party => party.IsClient)
                        .OrderBy(party => party.Id)
                        .Select(party => party.Contact!.LegalName ?? party.Contact!.LastName)
                        .FirstOrDefault(),
                    "NOCASE"))
                .ThenBy(matter => EF.Functions.Collate(matter.Name, "NOCASE")),
            (MatterSort.Client, true) => pinned
                .ThenBy(matter => !matter.Parties.Any(party => party.IsClient))
                .ThenByDescending(matter => EF.Functions.Collate(
                    matter.Parties
                        .Where(party => party.IsClient)
                        .OrderBy(party => party.Id)
                        .Select(party => party.Contact!.LegalName ?? party.Contact!.LastName)
                        .FirstOrDefault(),
                    "NOCASE"))
                .ThenBy(matter => EF.Functions.Collate(matter.Name, "NOCASE")),

            (MatterSort.LastActivity, false) => pinned.ThenBy(matter => database.Activities
                .Where(activity => activity.MatterId == matter.Id)
                .Max(activity => (DateTimeOffset?)activity.OccurredAt)),
            (MatterSort.LastActivity, true) => pinned.ThenByDescending(matter => database.Activities
                .Where(activity => activity.MatterId == matter.Id)
                .Max(activity => (DateTimeOffset?)activity.OccurredAt)),

            // Default. The subqueries are repeated inline rather than factored into a helper: EF cannot
            // see through a method call and fails to translate the ORDER BY.
            //
            // Matters with no deadline sort last either way, a blank cell is not urgent, and SQLite
            // orders NULLs first, which would otherwise bury the overdue rows underneath them.
            (_, false) => pinned
                .ThenBy(matter => !database.Deadlines
                    .Any(deadline => deadline.MatterId == matter.Id && !deadline.IsDone))
                .ThenBy(matter => database.Deadlines
                    .Where(deadline => deadline.MatterId == matter.Id && !deadline.IsDone)
                    .Min(deadline => (DateOnly?)deadline.Date)),
            (_, true) => pinned
                .ThenBy(matter => !database.Deadlines
                    .Any(deadline => deadline.MatterId == matter.Id && !deadline.IsDone))
                .ThenByDescending(matter => database.Deadlines
                    .Where(deadline => deadline.MatterId == matter.Id && !deadline.IsDone)
                    .Min(deadline => (DateOnly?)deadline.Date)),
        };
    }
}
