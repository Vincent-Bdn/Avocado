using Avocado.Server.Features.Contacts;
using Avocado.Server.Features.Contacts.Enums;
using Avocado.Server.Features.Matters;
using Avocado.Server.Features.Matters.Endpoints;
using Avocado.Server.Features.Matters.Endpoints.Dtos;
using Avocado.Server.Features.Matters.Enums;
using Avocado.Server.Tests.Dashboards;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Avocado.Server.Tests.Matters;

/// <summary>
/// The order of the liste des dossiers, which a lawyer with more than 25 of them asked to choose.
///
/// <para>The endpoint could already sort; what it could not do was sort the way she reads. SQLite
/// compares bytes, so a dossier typed in lower case fell below every one in capitals, and favourites
/// were pinned within the page that had been fetched rather than in the query.</para>
/// </summary>
public class ListMattersSortTests : IDisposable
{
    private readonly TestVault _vault = new();
    private readonly FakeTimeProvider _clock = new(new DateTime(2026, 12, 9, 9, 0, 0, DateTimeKind.Utc));

    private Matter Matter(string name, string reference, bool favourite = false, string? client = null)
    {
        var matter = _vault.Save(new Matter
        {
            Reference = reference,
            Name = name,
            OpenedOn = new DateOnly(2026, 1, 6),
            HourlyRateCents = 24_000,
            IsFavourite = favourite,
        });

        if (client is not null)
        {
            var contact = _vault.Save(new Contact { Type = ContactType.Organisation, LegalName = client });

            _vault.Save(new MatterParty { MatterId = matter.Id, ContactId = contact.Id, IsClient = true });
        }

        return matter;
    }

    private async Task<IReadOnlyList<string>> NamesAsync(MatterSort sort, int take = 40)
    {
        var result = await ListMatters.HandleAsync(
            _vault.Database, _clock, search: null, sort: sort, take: take);

        return [.. Assert.IsType<Ok<MatterListPage>>(result).Value!.Items.Select(item => item.Name)];
    }

    [Fact]
    public async Task SortsByNameWithoutRegardToCase()
    {
        Matter("ZOLA / Dreyfus", "3");
        Matter("dupont c/ Martin", "1");
        Matter("BERNARD / SCI", "2");

        Assert.Equal(
            ["BERNARD / SCI", "dupont c/ Martin", "ZOLA / Dreyfus"],
            await NamesAsync(MatterSort.Name));
    }

    /// <summary>« Les dossiers épinglés restent en tête, quel que soit le tri. »</summary>
    [Theory]
    [InlineData(MatterSort.Name)]
    [InlineData(MatterSort.Reference)]
    [InlineData(MatterSort.Client)]
    [InlineData(MatterSort.LastActivity)]
    [InlineData(MatterSort.NextDeadline)]
    public async Task KeepsFavouritesOnTopWhateverTheSort(MatterSort sort)
    {
        Matter("ALPHA", "1", client: "Alpha SAS");
        Matter("ZULU", "9", favourite: true, client: "Zulu SARL");
        Matter("BRAVO", "2", client: "Bravo SA");

        Assert.Equal("ZULU", (await NamesAsync(sort))[0]);
    }

    /// <summary>
    /// Pinned in the query, not in the page. Sorted in memory after paging, a favourite that fell
    /// outside the rows fetched was simply absent from the top.
    /// </summary>
    [Fact]
    public async Task PinsAFavouriteThatWouldHaveFallenOffThePage()
    {
        Matter("ALPHA", "1");
        Matter("BRAVO", "2");
        Matter("ZULU", "9", favourite: true);

        Assert.Equal(["ZULU", "ALPHA"], await NamesAsync(MatterSort.Name, take: 2));
    }

    [Fact]
    public async Task SortsByClientAndLeavesDossiersWithoutOneLast()
    {
        Matter("Sans client", "1");
        Matter("Chez Zulu", "2", client: "zulu SARL");
        Matter("Chez Alpha", "3", client: "Alpha SAS");

        Assert.Equal(["Chez Alpha", "Chez Zulu", "Sans client"], await NamesAsync(MatterSort.Client));
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _vault.Dispose();
    }
}
