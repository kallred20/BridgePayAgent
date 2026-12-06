using BridgePay.Agent.Api;
using BridgePay.Agent.Messaging;
using BridgePay.Agent.PosLink;
using BridgePay.Agent.Storage;
using BridgePay.Agent.Terminals;
using BridgePay.Agent.Worker;
using Microsoft.Extensions.Hosting.WindowsServices;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "BridgePay Agent";
});

builder.Services.Configure<TerminalOptions>(
    builder.Configuration.GetSection("TerminalOptions"));
builder.Services.AddOptions<PaymentApiOptions>()
    .BindConfiguration(PaymentApiOptions.SectionName)
    .Validate(options => !string.IsNullOrWhiteSpace(options.EcrUsername) &&
        !string.IsNullOrEmpty(options.EcrPassword),
        "PaymentApi:EcrUsername and PaymentApi:EcrPassword are required.")
    .ValidateOnStart();

builder.Services.AddHostedService<Worker>();
builder.Services.AddHostedService<NightlyTerminalReports>();

var reportOutboxPath = builder.Configuration["TerminalReports:OutboxPath"] ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BridgePay", "terminal-reports");
builder.Services.AddSingleton(new TerminalReportOutbox(reportOutboxPath));

builder.Services.AddSingleton<PaxPosLinkClient>();
builder.Services.AddSingleton<IPaxPosLinkClient>(services => services.GetRequiredService<PaxPosLinkClient>());
builder.Services.AddSingleton<ITerminalReportReader>(services => services.GetRequiredService<PaxPosLinkClient>());
builder.Services.AddSingleton<IGiftCardCommandHandler, GiftCardCommandHandler>();
builder.Services.AddSingleton<ITerminalRegistry, TerminalRegistry>();
builder.Services.AddSingleton<IPubSubConsumer, PubSubConsumer>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<PaymentApiTokenCache>();
builder.Services.AddHttpClient<IPaymentApiClient, PaymentApiClient>()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<IExecutionStore, FileExecutionStore>();

var host = builder.Build();
host.Run();
