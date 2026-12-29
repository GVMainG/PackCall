using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace PackCall.Core.Test;

// Regression контракта пагинации E06-REQ-12 (ADR 0007 §4): pageSize<1 или pageNumber<1 → 400.
// Hardening AD-7, не сокращение: продакшен-код не меняется, тесты закрепляют наблюдаемое 400
// на трёх сервисных маршрутах. 400 маппится middleware ApiExceptionHandler (ArgumentException → 400),
// поэтому проверка идёт через реальный HTTP pipeline, а не прямым вызовом контроллера.
[Trait("Category", "Integration")]
[Trait("Module", "Campaigns")]
public sealed class PaginationContractPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public Task CampaignsPage_ZeroPageSize_Returns400() =>
        AssertPaginationRejectedAsync("/api/campaigns?pageSize=0");

    [PostgresFact]
    public Task CampaignsPage_ZeroPageNumber_Returns400() =>
        AssertPaginationRejectedAsync("/api/campaigns?pageNumber=0");

    [PostgresFact]
    public async Task CampaignDeliveriesPage_ZeroPageSize_Returns400()
    {
        // Маршрут доставок сначала проверяет существование кампании (404), поэтому нужна реальная кампания.
        var campaignId = await CreateStartedCampaignAsync();
        await AssertPaginationRejectedAsync($"/api/campaigns/{campaignId}/deliveries?pageSize=0");
    }

    [PostgresFact]
    public async Task CampaignDeliveriesPage_ZeroPageNumber_Returns400()
    {
        var campaignId = await CreateStartedCampaignAsync();
        await AssertPaginationRejectedAsync($"/api/campaigns/{campaignId}/deliveries?pageNumber=0");
    }

    [PostgresFact]
    public Task RecipientsPage_ZeroPageSize_Returns400() =>
        AssertPaginationRejectedAsync("/api/recipients?pageSize=0");

    [PostgresFact]
    public Task RecipientsPage_ZeroPageNumber_Returns400() =>
        AssertPaginationRejectedAsync("/api/recipients?pageNumber=0");

    private async Task AssertPaginationRejectedAsync(string url)
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(400, body.GetProperty("status").GetInt32());
    }
}
