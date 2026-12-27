using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace ModelConverter
{
    // Mirrors config.json, which sits next to the .exe.
    public class Config
    {
        public string donateUrl { get; set; }
        public string wingetPath { get; set; }   // optional override, used for testing
        public List<Requirement> requirements { get; set; }
        public List<Game> games { get; set; }

        public static Config Load(string path)
        {
            var config = new JavaScriptSerializer().Deserialize<Config>(File.ReadAllText(path));
            if (config == null) throw new InvalidDataException("The file is empty.");
            if (config.requirements == null) config.requirements = new List<Requirement>();
            if (config.games == null || config.games.Count == 0) throw new InvalidDataException("No games are listed.");
            foreach (var g in config.games)
                if (string.IsNullOrEmpty(g.id) || string.IsNullOrEmpty(g.name))
                    throw new InvalidDataException("Every game needs an id and a name.");
            return config;
        }

        // Only ever open real PayPal pages from the donate button.
        public Uri DonateLink()
        {
            Uri uri;
            if (!Uri.TryCreate((donateUrl ?? "").Trim(), UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
            string host = uri.Host.ToLowerInvariant();
            bool paypal = host == "paypal.com" || host.EndsWith(".paypal.com") || host == "paypal.me" || host == "www.paypal.me";
            return paypal ? uri : null;
        }
    }

    public class Game
    {
        public string id { get; set; }
        public string name { get; set; }
        public string format { get; set; }
        public string scene { get; set; }
        public string color { get; set; }
        public List<string> folders { get; set; }   // usual install locations; may use %VARIABLES% and *
    }

    // Remembered between runs in %LOCALAPPDATA%\ModelConverter\state.json.
    public class State
    {
        public bool setupFinished { get; set; }
        public Dictionary<string, string> folders { get; set; }   // game id -> where to save

        public Dictionary<string, string> sources { get; set; }   // game id -> where the game is

        public State() { folders = new Dictionary<string, string>(); sources = new Dictionary<string, string>(); }

        public static State Load(string path)
        {
            try
            {
                var state = new JavaScriptSerializer().Deserialize<State>(File.ReadAllText(path)) ?? new State();
                if (state.folders == null) state.folders = new Dictionary<string, string>();
                if (state.sources == null) state.sources = new Dictionary<string, string>();
                return state;
            }
            catch (Exception) { return new State(); }   // missing or damaged: treat as a first start
        }

        public void Save(string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, new JavaScriptSerializer().Serialize(this));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
