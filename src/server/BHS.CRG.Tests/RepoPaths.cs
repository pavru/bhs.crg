namespace BHS.CRG.Tests;

/// <summary>
/// Корень репозитория для тестов, которые читают его файлы: правила агентов, базовые уровни храповиков,
/// общие с клиентом примеры. Ищем каталог, содержащий <c>src/server/BHS.CRG.slnx</c>.
/// Тест стартует из <c>bin</c>, а файлы <c>AGENTS.md</c> есть и во вложенных каталогах.
///
/// <para>Помощник один (ревью PR #1508): копии в классах тестов расходились бы признаком и сообщением.</para>
/// </summary>
internal static class RepoPaths
{
    public static string Root { get; } = Find();

    /// <summary>Путь к файлу репозитория по частям от корня: <c>RepoPaths.File("src", "client", …)</c>.</summary>
    public static string File(params string[] parts) => Path.Combine([Root, .. parts]);

    private static string Find()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(Path.Combine(dir.FullName, "src", "server", "BHS.CRG.slnx")))
            dir = dir.Parent;
        return dir?.FullName
            ?? throw new InvalidOperationException(
                "Не найден корень репозитория (src/server/BHS.CRG.slnx) выше " + AppContext.BaseDirectory +
                " — тест читает файлы репозитория, и без них сверять нечего.");
    }
}
