using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using PackCall.Api.Controllers;
using PackCall.Api.Models;
using PackCall.Core.Channels;

namespace PackCall.Api.OpenApi;

/// <summary>
/// Настраивает OpenAPI-контракт PackCall: перечисление каналов из реестра и заголовок Location у создания кампании.
/// </summary>
public static class PackCallOpenApi
{
    /// <summary>
    /// Добавляет трансформеры OpenAPI: перечисление каналов из реестра и заголовок Location у создания кампании.
    /// </summary>
    public static OpenApiOptions AddPackCallTransformers(this OpenApiOptions options)
    {
        options.AddSchemaTransformer((schema, context, _) =>
        {
            if (context.JsonTypeInfo.Type == typeof(CreateCampaignRequest) &&
                schema.Properties?["channels"] is OpenApiSchema { Items: OpenApiSchema channel })
            {
                channel.Enum = ChannelEnum();
            }
            if (context.JsonTypeInfo.Type == typeof(CampaignOperatorRequest) &&
                schema.Properties?["channel"] is OpenApiSchema operatorChannel)
            {
                operatorChannel.Enum = ChannelEnum();
            }
            return Task.CompletedTask;
        });
        options.AddOperationTransformer((operation, context, _) =>
        {
            if (context.Description.ActionDescriptor is ControllerActionDescriptor action &&
                action.ControllerTypeInfo.AsType() == typeof(CampaignsController) &&
                action.MethodInfo.Name == nameof(CampaignsController.CreateCampaign) &&
                operation.Responses?["201"] is OpenApiResponse created)
            {
                created.Headers ??= new Dictionary<string, IOpenApiHeader>();
                created.Headers["Location"] = new OpenApiHeader
                {
                    Required = true,
                    Description = "URL деталей созданной кампании.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uri" }
                };
            }
            return Task.CompletedTask;
        });
        return options;
    }

    /// <summary>Создаёт список узлов JSON с именами каналов для перечисления в схеме.</summary>
    /// <remarks>Новые узлы на каждый вызов: JsonNode нельзя разделять между схемами, у каждого свой родитель.</remarks>
    private static List<JsonNode> ChannelEnum() =>
        ChannelRegistry.Names.Select(value => (JsonNode)JsonValue.Create(value)!).ToList();
}
