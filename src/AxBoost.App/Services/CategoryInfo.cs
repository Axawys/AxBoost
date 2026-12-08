using AxBoost.Core.Tweaks;

namespace AxBoost.App.Services;

public sealed record CategoryInfo(TweakCategory Category, string Title)
{
    public static readonly IReadOnlyList<CategoryInfo> All =
    [
        new(TweakCategory.Privacy, "Телеметрия и приватность"),
        new(TweakCategory.Interface, "Интерфейс и фон"),
        new(TweakCategory.Gaming, "Игровые"),
        new(TweakCategory.Services, "Службы"),
        new(TweakCategory.Network, "Сеть"),
    ];
}
