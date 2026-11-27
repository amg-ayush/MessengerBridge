using System.Runtime.CompilerServices;

// Сохраняем ссылки на публичные типы для потребителей прежней сборки MessengerBridge.
[assembly: TypeForwardedTo(typeof(MessengerBridge.Configuration.BridgeOptions))]
[assembly: TypeForwardedTo(typeof(MessengerBridge.Configuration.EndpointOptions))]
[assembly: TypeForwardedTo(typeof(MessengerBridge.IncomingMessage))]
[assembly: TypeForwardedTo(typeof(MessengerBridge.MessageAttachment))]
[assembly: TypeForwardedTo(typeof(MessengerBridge.OutboxItem))]
[assembly: TypeForwardedTo(typeof(MessengerBridge.Persistence.BridgeStore))]
[assembly: TypeForwardedTo(typeof(MessengerBridge.Platform))]
[assembly: TypeForwardedTo(typeof(MessengerBridge.PollBatch))]
[assembly: TypeForwardedTo(typeof(MessengerBridge.Services.MessageFormatter))]
