using System.Text.Json.Serialization;
using PackCall.Api.Middleware;
using PackCall.Api.OpenApi;
using PackCall.Core.Hosting;
using PackCall.Core.Services;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators;

try
{
    var builder = WebApplication.CreateBuilder(args);

    PackCallHosting.LoadConfiguration(builder.Configuration, builder.Environment.EnvironmentName, args);
    // Страж окружения до DI: собственные срезы проверяют модули операторов.
    var environment = PackCallConfiguration.ParseEnvironment(builder.Configuration);
    builder.Services.AddPackCallLogging(builder.Configuration, "PackCall.Api");

    builder.Services.AddControllers().AddJsonOptions(options =>
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
    builder.Services.AddOpenApi(options => options.AddPackCallTransformers());
    builder.Services.AddProblemDetails();
    builder.Services.AddExceptionHandler<ApiExceptionHandler>();

    builder.Services.AddStorage(PackCallHosting.ConnectionString(builder.Configuration));
    builder.Services.AddCampaignManagement();
    builder.Services.AddOptions<CampaignSendingOptions>()
        .BindConfiguration("Campaigns")
        .Validate(options => options.MaxSendingAge > TimeSpan.Zero, "Campaigns:MaxSendingAge must be positive.")
        .ValidateOnStart();
    builder.Services.AddOperatorCatalog(builder.Configuration, environment);
    builder.Services.AddSchemaGate(environment);
    builder.Services.AddPerformanceMeasurement(builder.Configuration, "api");

    var app = builder.Build();

    app.UseExceptionHandler();
    app.UseStatusCodePages();
    if (app.Environment.IsDevelopment())
    {
        app.MapOpenApi();
        app.UseSwaggerUI(options => options.SwaggerEndpoint("/openapi/v1.json", "PackCall API v1"));
    }

    app.MapControllers();

    app.Run();
    return 0;
}
catch (PackCallConfigurationException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"PackCall.Api startup/run failed ({exception.GetType().Name}).");
    return 1;
}
