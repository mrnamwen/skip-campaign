namespace LocalExile.Mods.SkipCampaign;

internal static class SkipCampaignLang
{
    internal static volatile bool Zh;
    internal static string T(string en, string zh) => Zh ? zh : en;
}
