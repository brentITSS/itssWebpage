using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using email_processor_function.Services;

var builder = FunctionsApplication.CreateBuilder(args);

builder.ConfigureFunctionsWebApplication();

builder.Services
    .AddApplicationInsightsTelemetryWorkerService()
    .ConfigureFunctionsApplicationInsights();
builder.Services.AddHttpClient<IOpenAiWorkflowService, OpenAiWorkflowService>();
builder.Services.AddScoped<IGraphEmailReader, GraphEmailReader>();
builder.Services.AddScoped<email_processor_function.Services.PdfForm.PdfFormEmailProcessor>();

builder.Build().Run();
