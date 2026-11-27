using MessengerBridge.Application;

namespace MessengerBridge;

/// <summary>
/// Точка входа приложения MessengerBridge.
/// </summary>
public static class Program
{
    /// <summary>
    /// Передаёт управление приложению моста.
    /// </summary>
    /// <param name="args">Аргументы командной строки.</param>
    /// <returns>Код завершения процесса.</returns>
    private static Task<int> Main(string[] args) => BridgeApplication.Run(args);
}