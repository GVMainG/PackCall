using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PackCall.Api.Models;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Contacts")]
public sealed class ContactImportApiPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task ImportReportsPartialSuccessAndKeepsValidContacts()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        using var seed = await client.PostAsJsonAsync("/api/contacts",
            new { channels = new[] { new { channel = "email", address = "occupied@example.com" } } });
        Assert.Equal(HttpStatusCode.Created, seed.StatusCode);

        var request = new
        {
            contacts = new object[]
            {
                new { displayName = "Анна", channels = new[] { new { channel = "email", address = " Anna@Example.COM " } } },
                new { channels = new[] { new { channel = "email", address = "bad" } } },
                new { channels = new[] { new { channel = "email", address = "occupied@example.com" } } },
                new { channels = new[] { new { channel = "telegram", address = " +0042 " } } },
                new { channels = new[] { new { channel = "email", address = " ANNA@Example.com " } } }
            }
        };
        using var response = await client.PostAsJsonAsync("/api/contacts/import", request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var report = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, report.GetProperty("importedCount").GetInt32());
        Assert.Equal(3, report.GetProperty("skippedCount").GetInt32());
        var skipped = report.GetProperty("skipped").EnumerateArray().ToArray();
        Assert.Equal([2, 3, 5], skipped.Select(item => item.GetProperty("recordNumber").GetInt32()));
        // Исходные значения возвращаются без нормализации.
        Assert.Equal("bad", skipped[0].GetProperty("contact").GetProperty("channels")[0].GetProperty("address").GetString());
        Assert.Equal(" ANNA@Example.com ", skipped[2].GetProperty("contact").GetProperty("channels")[0].GetProperty("address").GetString());
        Assert.All(skipped, item => Assert.NotEmpty(item.GetProperty("reasons").EnumerateArray()));
        Assert.Contains("занят", skipped[1].GetProperty("reasons")[0].GetString());

        var page = (await client.GetFromJsonAsync<PageResponse<ContactResponse>>("/api/contacts?pageSize=100"))!;
        Assert.Equal(3, page.TotalCount);
        var anna = Assert.Single(page.Items, contact => contact.DisplayName == "Анна");
        Assert.Equal(new ContactChannelResponse("email", "anna@example.com"), Assert.Single(anna.Channels));
        Assert.Contains(page.Items, contact => contact.Channels.SequenceEqual([new ContactChannelResponse("telegram", "42")]));
    }

    [PostgresFact]
    public async Task FullyRejectedBatchReturnsAllOriginalRecords()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var request = new
        {
            firstRecordNumber = 4,
            contacts = new object[]
            {
                new { displayName = "Ошибка", channels = new[] { new { channel = "email", address = "bad" } } },
                new { channels = new[] { new { channel = "telegram", address = "0" } } },
                new { displayName = "Без адресов" }
            }
        };
        using var response = await client.PostAsJsonAsync("/api/contacts/import", request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var report = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, report.GetProperty("importedCount").GetInt32());
        Assert.Equal(3, report.GetProperty("skippedCount").GetInt32());
        var skipped = report.GetProperty("skipped").EnumerateArray().ToArray();
        Assert.Equal([4, 5, 6], skipped.Select(item => item.GetProperty("recordNumber").GetInt32()));
        Assert.Equal("Ошибка", skipped[0].GetProperty("contact").GetProperty("displayName").GetString());
        Assert.Equal("0", skipped[1].GetProperty("contact").GetProperty("channels")[0].GetProperty("address").GetString());
        Assert.Equal("Без адресов", skipped[2].GetProperty("contact").GetProperty("displayName").GetString());
        Assert.All(skipped, item => Assert.NotEmpty(item.GetProperty("reasons").EnumerateArray()));
        var page = (await client.GetFromJsonAsync<PageResponse<ContactResponse>>("/api/contacts"))!;
        Assert.Equal(0, page.TotalCount);
    }

    [PostgresFact]
    public async Task RejectsOversizedEmptyBatchAndInvalidRecordNumber()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var record = new { channels = new[] { new { channel = "email", address = "a@b.c" } } };
        using var oversized = await client.PostAsJsonAsync("/api/contacts/import",
            new { contacts = Enumerable.Repeat(record, 10001).ToArray() });
        await AssertProblemAsync(oversized, HttpStatusCode.BadRequest);
        using var empty = await client.PostAsJsonAsync("/api/contacts/import", new { contacts = Array.Empty<object>() });
        await AssertProblemAsync(empty, HttpStatusCode.BadRequest);
        using var zeroNumber = await client.PostAsJsonAsync("/api/contacts/import",
            new { firstRecordNumber = 0, contacts = new[] { record } });
        await AssertProblemAsync(zeroNumber, HttpStatusCode.BadRequest);
        var page = (await client.GetFromJsonAsync<PageResponse<ContactResponse>>("/api/contacts"))!;
        Assert.Equal(0, page.TotalCount);
    }

    [PostgresFact]
    public async Task RetryAfterLostResponseCreatesNoDuplicates()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var request = new
        {
            contacts = new[]
            {
                new { channels = new[] { new { channel = "email", address = "first@example.com" } } },
                new { channels = new[] { new { channel = "telegram", address = "42" } } }
            }
        };
        using var first = await client.PostAsJsonAsync("/api/contacts/import", request);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(2, (await first.Content.ReadFromJsonAsync<ImportContactsResponse>())!.ImportedCount);

        // Повтор того же пакета после потери ответа: подтверждённые данные сохранены, дублей нет.
        using var retry = await client.PostAsJsonAsync("/api/contacts/import", request);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var report = (await retry.Content.ReadFromJsonAsync<ImportContactsResponse>())!;
        Assert.Equal(0, report.ImportedCount);
        Assert.Equal(2, report.SkippedCount);
        Assert.Equal([1, 2], report.Skipped.Select(skip => skip.RecordNumber));
        var page = (await client.GetFromJsonAsync<PageResponse<ContactResponse>>("/api/contacts"))!;
        Assert.Equal(2, page.TotalCount);
    }

    [PostgresFact]
    public async Task RecordNumbersContinueAcrossPackets()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        using var first = await client.PostAsJsonAsync("/api/contacts/import", new
        {
            firstRecordNumber = 1,
            contacts = new[]
            {
                new { channels = new[] { new { channel = "email", address = "first@example.com" } } },
                new { channels = new[] { new { channel = "email", address = "bad" } } }
            }
        });
        var firstReport = (await first.Content.ReadFromJsonAsync<ImportContactsResponse>())!;
        Assert.Equal(2, Assert.Single(firstReport.Skipped).RecordNumber);

        using var second = await client.PostAsJsonAsync("/api/contacts/import", new
        {
            firstRecordNumber = 3,
            contacts = new[]
            {
                new { channels = new[] { new { channel = "telegram", address = "0" } } },
                new { channels = new[] { new { channel = "telegram", address = "42" } } }
            }
        });
        var secondReport = (await second.Content.ReadFromJsonAsync<ImportContactsResponse>())!;
        Assert.Equal(3, Assert.Single(secondReport.Skipped).RecordNumber);
        var page = (await client.GetFromJsonAsync<PageResponse<ContactResponse>>("/api/contacts"))!;
        Assert.Equal(2, page.TotalCount);
    }

    [PostgresFact]
    public async Task FileOf10001RecordsReportsSkipsAcrossPacketsAndRetryCreatesNoDuplicates()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        // Файл из 10 001 записи: ошибочны первая и последняя, запись 9999 дублирует запись 2.
        var records = Enumerable.Range(1, 10001).Select(number => number switch
        {
            1 => new { channels = new[] { new { channel = "email", address = "bad" } } },
            9999 => new { channels = new[] { new { channel = "email", address = "user2@example.com" } } },
            10001 => new { channels = new[] { new { channel = "telegram", address = "0" } } },
            _ => new { channels = new[] { new { channel = "email", address = $"user{number}@example.com" } } }
        }).ToArray();

        using var first = await client.PostAsJsonAsync("/api/contacts/import",
            new { firstRecordNumber = 1, contacts = records[..10000] });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstReport = (await first.Content.ReadFromJsonAsync<ImportContactsResponse>())!;
        Assert.Equal(9998, firstReport.ImportedCount);
        Assert.Equal([1, 9999], firstReport.Skipped.Select(skip => skip.RecordNumber));

        using var second = await client.PostAsJsonAsync("/api/contacts/import",
            new { firstRecordNumber = 10001, contacts = records[10000..] });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondReport = (await second.Content.ReadFromJsonAsync<ImportContactsResponse>())!;
        Assert.Equal(0, secondReport.ImportedCount);
        Assert.Equal(10001, Assert.Single(secondReport.Skipped).RecordNumber);

        var page = (await client.GetFromJsonAsync<PageResponse<ContactResponse>>("/api/contacts?pageSize=1"))!;
        Assert.Equal(9998, page.TotalCount);

        // Повторная загрузка всего файла после потери ответа не создаёт дублей.
        using var retryFirst = await client.PostAsJsonAsync("/api/contacts/import",
            new { firstRecordNumber = 1, contacts = records[..10000] });
        var retryFirstReport = (await retryFirst.Content.ReadFromJsonAsync<ImportContactsResponse>())!;
        Assert.Equal(0, retryFirstReport.ImportedCount);
        Assert.Equal(10000, retryFirstReport.SkippedCount);
        using var retrySecond = await client.PostAsJsonAsync("/api/contacts/import",
            new { firstRecordNumber = 10001, contacts = records[10000..] });
        var retrySecondReport = (await retrySecond.Content.ReadFromJsonAsync<ImportContactsResponse>())!;
        Assert.Equal(0, retrySecondReport.ImportedCount);
        Assert.Equal(1, retrySecondReport.SkippedCount);
        var after = (await client.GetFromJsonAsync<PageResponse<ContactResponse>>("/api/contacts?pageSize=1"))!;
        Assert.Equal(9998, after.TotalCount);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((int)status, body.GetProperty("status").GetInt32());
    }
}
