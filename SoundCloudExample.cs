using BetterRadio.Api;
using MSCLoader;
using UnityEngine;

namespace SoundCloudExample
{
    /// <summary>
    /// MSCLoader entry point. Registration through BetterRadioApi makes the
    /// station appear in car radios, home stereos and portable radios.
    /// </summary>
    public class SoundCloudExample : Mod
    {
        public override string ID => "SoundCloudExample"; // Your (unique) mod ID
        public override string Name => "SoundCloud Example"; // Your mod name
        public override string Author => "ArtyomK"; // Name of the Author (your name)
        public override string Version => "1.1.0"; // Version
        public override string Description =>
            ExampleText.Get(
                "Adds a SoundCloud station (90–92 MHz) via the BetterRadio API",
                "Добавляет станцию SoundCloud (90–92 МГц) через API BetterRadio");
        public override Game SupportedGames => Game.MySummerCar_And_MyWinterCar;

        private SoundCloudStationModule _module;

        public override void ModSetup()
        {
            SetupFunction(Setup.OnLoad, Mod_OnLoad);
        }

        private void Mod_OnLoad()
        {
            _module = new SoundCloudStationModule();
            BetterRadioApi.RegisterModule(_module);
        }
    }

    /// <summary>Tiny English/Russian helper for the example UI.</summary>
    internal static class ExampleText
    {
        private static bool? _russian;

        internal static bool IsRussian
        {
            get
            {
                if (!_russian.HasValue)
                {
                    bool value = false;
                    try
                    {
                        value = Application.systemLanguage == SystemLanguage.Russian;
                    }
                    catch { }
                    _russian = value;
                }
                return _russian.Value;
            }
        }

        internal static string Get(string english, string russian)
        {
            return IsRussian ? russian : english;
        }
    }
}
