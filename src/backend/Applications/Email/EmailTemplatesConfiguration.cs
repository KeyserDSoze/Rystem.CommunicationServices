using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Infrastructures.Templates;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Email templates are off unless EmailTemplates:Enabled says otherwise.</summary>
public static class EmailTemplatesConfiguration
{
    public static bool Enabled(IConfiguration configuration) => configuration.GetValue<bool>("EmailTemplates:Enabled");

    public static void AddEmailTemplates(this IServiceCollection services)
    {
        services.AddSingleton<ITemplateHtmlInspector, MimeKitTemplateHtmlInspector>();
        services.AddSingleton<TemplateCompiler>();
        services.AddSingleton<PostgresTemplateStore>();
        services.AddSingleton<ITemplateStore>(sp => sp.GetRequiredService<PostgresTemplateStore>());
        services.AddSingleton<TemplateService>();
        services.AddSingleton<ITemplateTestSendStore, PostgresTemplateTestSendStore>();
        services.AddSingleton<TemplateTestSendService>();
    }
}
