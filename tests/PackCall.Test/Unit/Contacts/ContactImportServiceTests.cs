using PackCall.Core.Entities;
using PackCall.Core.Services;

namespace PackCall.Core.Test;

[Collection("ChannelRegistry")]
[Trait("Category", "Unit")]
[Trait("Module", "Contacts")]
public sealed class ContactImportServiceTests
{
    private readonly FakeContactRepository _repository = new();
    private readonly ContactImportService _service;

    public ContactImportServiceTests() => _service = new ContactImportService(_repository);

    [Fact]
    public async Task PartialSuccessSavesValidAndReportsSkipsWithNumbersAndReasons()
    {
        await _repository.CreateAsync(Contact.Create([("email", "occupied@example.com")], DateTime.UnixEpoch), default);
        ContactImportEntry[] entries =
        [
            new("Анна", [("email", " Anna@Example.COM ")]),
            new(null, [("email", "bad")]),
            new(null, [("email", "occupied@example.com")]),
            new(null, [("telegram", " +0042 ")]),
            new(null, [("email", "ANNA@Example.com")])
        ];

        var result = await _service.ImportAsync(7, entries, CancellationToken.None);

        Assert.Equal(2, result.ImportedCount);
        Assert.Equal([8, 9, 11], result.Skipped.Select(skip => skip.RecordNumber));
        Assert.All(result.Skipped, skip => Assert.NotEmpty(skip.Reasons));
        Assert.Equal("Адрес канала уже занят.", result.Skipped[1].Reasons[0]);
        Assert.Equal("Адрес канала уже занят.", result.Skipped[2].Reasons[0]);
        Assert.Equal(3, _repository.Items.Count);
        var anna = Assert.Single(_repository.Items, contact => contact.DisplayName == "Анна");
        Assert.Equal("anna@example.com", Assert.Single(anna.Channels).Address);
        Assert.Equal("42", Assert.Single(_repository.Items, contact => contact.Channels.Any(c => c.Channel == "telegram")).Channels.Single().Address);
    }

    [Fact]
    public async Task FullyRejectedBatchReportsEveryRecord()
    {
        ContactImportEntry[] entries =
        [
            new(null, [("email", "bad")]),
            new(null, [("telegram", "0")]),
            new(null, null)
        ];

        var result = await _service.ImportAsync(1, entries, CancellationToken.None);

        Assert.Equal(0, result.ImportedCount);
        Assert.Equal([1, 2, 3], result.Skipped.Select(skip => skip.RecordNumber));
        Assert.All(result.Skipped, skip => Assert.NotEmpty(skip.Reasons));
        Assert.Empty(_repository.Items);
    }

    [Fact]
    public async Task RejectsOversizedEmptyBatchAndZeroRecordNumber()
    {
        var oversized = Enumerable.Repeat(new ContactImportEntry(null, [("email", "a@b.c")]), 10001).ToArray();
        await Assert.ThrowsAsync<ArgumentException>(() => _service.ImportAsync(1, oversized, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => _service.ImportAsync(1, [], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _service.ImportAsync(0, [new(null, [("email", "a@b.c")])], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _service.ImportAsync(int.MaxValue, [new(null, [("email", "a@b.c")]), new(null, [("email", "b@c.d")])], CancellationToken.None));
        Assert.Empty(_repository.Items);
    }

    [Fact]
    public async Task DisplayNameViolationsSkipOnlyOffendingRecords()
    {
        ContactImportEntry[] entries =
        [
            new(new string('a', 256), [("email", "long@example.com")]),
            new("bad\0name", [("email", "nul@example.com")]),
            new("Имя", [("email", "ok@example.com")])
        ];

        var result = await _service.ImportAsync(1, entries, CancellationToken.None);

        Assert.Equal(1, result.ImportedCount);
        Assert.Equal([1, 2], result.Skipped.Select(skip => skip.RecordNumber));
        Assert.Equal("Имя", Assert.Single(_repository.Items).DisplayName);
    }

    [Fact]
    public async Task NullRecordAndNullChannelAreReportedAsSkips()
    {
        ContactImportEntry[] entries = [new(null, null), new(null, [(null, "42")])];

        var result = await _service.ImportAsync(1, entries, CancellationToken.None);

        Assert.Equal(0, result.ImportedCount);
        Assert.Equal(2, result.Skipped.Count);
        Assert.Equal("Укажите хотя бы один адрес контакта.", result.Skipped[0].Reasons[0]);
        Assert.Equal("Укажите канал и адрес для каждой записи.", result.Skipped[1].Reasons[0]);
    }

    [Fact]
    public async Task CancellationStopsImportWithoutSaving()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _service.ImportAsync(1, [new(null, [("email", "a@b.c")])], cancelled.Token));
        Assert.Empty(_repository.Items);
    }
}
