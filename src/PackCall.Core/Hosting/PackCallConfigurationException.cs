namespace PackCall.Core.Hosting;

/// <summary>Возникает при недопустимой конфигурации PackCall, когда приложение не может работать.</summary>
public sealed class PackCallConfigurationException(string message) : Exception(message);
