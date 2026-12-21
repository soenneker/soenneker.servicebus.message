using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using System.Text.Json;
using System;
using System.Runtime.Serialization;
using System.Text;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.ServiceBus.Message.Abstract;
using Soenneker.Utils.Json;

namespace Soenneker.ServiceBus.Message;

public sealed class ServiceBusMessageUtil : IServiceBusMessageUtil
{
    private static readonly Action<ILogger, string, string, Exception?> _creating =
        LoggerMessage.Define<string, string>(LogLevel.Debug, default, "Creating message ({Type}): {Message}",
            new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string, int, Exception?> _oversized =
        LoggerMessage.Define<string, int>(LogLevel.Error, default, "== ServiceBusMessageUtil: Message size is over limit. Type: {Type}, Size: {SizeBytes} bytes");

    private const int _messageLimitBytes = 260_096;
    private static readonly Encoding _utf8 = Encoding.UTF8;

    private readonly bool _log;
    private readonly ILogger<ServiceBusMessageUtil> _logger;

    public ServiceBusMessageUtil(IConfiguration config, ILogger<ServiceBusMessageUtil> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        _logger = logger;
        _log = config.GetValue<bool>("Azure:ServiceBus:Log");
    }

    [RequiresUnreferencedCode("The legacy serializer uses reflection. Supply a generated JsonSerializerContext instead.")]
    [RequiresDynamicCode("The legacy serializer may require runtime code generation. Supply a generated JsonSerializerContext instead.")]
    public ServiceBusMessage? BuildMessage<TMessage>(TMessage message, string type) where TMessage : Messages.Base.Message
    {
        return BuildMessageStjUtf8(message, type, null, static (value, _) => JsonUtil.SerializeToUtf8Bytes(value),
            static (value, _) => JsonUtil.Serialize(value));
    }

    public ServiceBusMessage? BuildMessage<TMessage>(TMessage message, string type, JsonSerializerContext jsonContext) where TMessage : Messages.Base.Message
    {
        ArgumentNullException.ThrowIfNull(jsonContext);
        return BuildMessageStjUtf8(message, type, jsonContext,
            static (value, context) => JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), context!),
            static (value, context) => JsonSerializer.Serialize(value, value.GetType(), context!));
    }

    private ServiceBusMessage? BuildMessageStjUtf8<TMessage>(TMessage message, string type, JsonSerializerContext? context,
        Func<TMessage, JsonSerializerContext?, byte[]> serialize,
        Func<TMessage, JsonSerializerContext?, string?> serializeForLog) where TMessage : Messages.Base.Message
    {
        try
        {
            byte[]? utf8Bytes = serialize(message, context);

            if (utf8Bytes is null)
                throw new SerializationException("Couldn't serialize message of type " + type);

            int size = utf8Bytes.Length;

            if (size > _messageLimitBytes)
            {
                _oversized(_logger, type, size, null);

                return null;
            }

            if (_log && _logger.IsEnabled(LogLevel.Debug))
            {
                string payload = _utf8.GetString(utf8Bytes);
                _creating(_logger, type, payload, null);
            }

            var sbMessage = new ServiceBusMessage(utf8Bytes)
            {
                ApplicationProperties =
                {
                    ["type"] = type
                }
            };

            return sbMessage;
        }
        catch (Exception ex)
        {
            LogCriticalError(ex, type, message, context, serializeForLog);
            return null;
        }
    }

    private void LogCriticalError<TMessage>(Exception ex, string type, TMessage message, JsonSerializerContext? context,
        Func<TMessage, JsonSerializerContext?, string?> serialize)
    {
        if (!_logger.IsEnabled(LogLevel.Critical))
            return;

        if (_log)
        {
            try
            {
                string? serialized = serialize(message, context);

                _logger.LogCritical(ex, "== ServiceBusMessageUtil: Error building service bus message. Type: {Type}, Message: {Message}", type, serialized);
            }
            catch
            {
                _logger.LogCritical(ex, "== ServiceBusMessageUtil: Error building service bus message. Type: {Type}; payload could not be serialized for logging", type);
            }
        }
        else
        {
            _logger.LogCritical(ex, "== ServiceBusMessageUtil: Error building service bus message. Type: {Type}", type);
        }
    }
}
