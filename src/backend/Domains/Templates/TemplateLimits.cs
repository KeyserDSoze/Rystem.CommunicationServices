namespace Rystem.CommunicationServices.Domains.Templates;

/// <summary>Every bound of specs/011-email-templates. Sizes are UTF-8 bytes.</summary>
public static class TemplateLimits
{
    public const int MaximumSubjectSourceBytes = 500;
    public const int MaximumHtmlSourceBytes = 48 * 1024;
    public const int MaximumTextSourceBytes = 32 * 1024;
    public const int MaximumNodes = 2000;
    public const int MaximumBlockDepth = 4;
    public const int MaximumIterations = 1000;
    public const int MaximumPathSegments = 8;
    /// <summary>Containers from the variables object, which is depth 1.</summary>
    public const int MaximumVariableDepth = 4;
    public const int MaximumValues = 500;
    public const int MaximumContainerSize = 100;
    public const int MaximumStringBytes = 8 * 1024;
    public const int MaximumVariableBytes = 32 * 1024;
    public const long MaximumInteger = 9_007_199_254_740_991;
}
