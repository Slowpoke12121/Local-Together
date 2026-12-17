using System;
using System.Collections.Generic;
using System.Linq;

namespace MultiplayerLocalHost.Services
{
    /// <summary>v3 stage 1: kind of a multiplayer server entry in our own list.</summary>
    public enum ServerKind
    {
        Official,
        LocalTogether,
        BeatTogether,
        Custom,
    }

    /// <summary>v3 stage 1: one entry of our own "Play on" server list.</summary>
    public sealed class ServerEntry
    {
        public ServerKind Kind { get; set; }
        public string Name { get; set; } = string.Empty;
        public string ApiUrl { get; set; } = string.Empty;
        public string StatusUri { get; set; } = string.Empty;
        public int MaxPartySize { get; set; } = 5;
        public bool DisableSsl { get; set; }

        public bool IsOfficial => Kind == ServerKind.Official;

        public override string ToString() => Name;
    }

    /// <summary>
    /// v3 stage 1: replaces BeatTogether.Config / BeatTogether.Registries.ServerDetailsRegistry.
    /// Own catalog of multiplayer servers + current selection. The actual redirection of the
    /// vanilla multiplayer API is done by MultiplayerCore's NetworkConfigPatcher
    /// (UseCustomApiServer / UseOfficialServer), which is a library and not BeatTogether
    /// infrastructure.
    /// </summary>
    public sealed class ServerCatalog
    {
        public static ServerCatalog? Instance;

        public const string OfficialServerName = "Official Servers";
        public const string LocalServerNamePrefix = "Local Together (";

        private readonly object _sync = new object();
        private readonly List<ServerEntry> _servers = new List<ServerEntry>();
        private ServerEntry _selected;

        /// <summary>Raised after the selected server changed (UI hook, may be called from any thread).</summary>
        public event Action? SelectionChanged;

        public ServerCatalog()
        {
            Instance = this;
            _selected = new ServerEntry
            {
                Kind = ServerKind.Official,
                Name = OfficialServerName,
                ApiUrl = string.Empty,
                StatusUri = string.Empty,
                MaxPartySize = 0,
                DisableSsl = false,
            };
            _servers.Add(_selected);
        }

        public ServerEntry Selected => _selected;

        public IReadOnlyList<ServerEntry> Servers
        {
            get
            {
                lock (_sync) { return _servers.ToArray(); }
            }
        }

        public ServerEntry? FindByApiUrl(string? apiUrl)
        {
            if (string.IsNullOrEmpty(apiUrl))
                return null;
            lock (_sync)
            {
                foreach (var s in _servers)
                {
                    if (string.Equals(s.ApiUrl, apiUrl, StringComparison.OrdinalIgnoreCase))
                        return s;
                }
            }
            return null;
        }

        /// <summary>Finds an existing entry by ApiUrl or adds a new one.</summary>
        public ServerEntry GetOrAdd(string name, ServerKind kind, string apiUrl, string statusUri,
            int maxPartySize, bool disableSsl)
        {
            lock (_sync)
            {
                foreach (var s in _servers)
                {
                    if (string.Equals(s.ApiUrl, apiUrl, StringComparison.OrdinalIgnoreCase))
                        return s;
                }

                var entry = new ServerEntry
                {
                    Kind = kind,
                    Name = name,
                    ApiUrl = apiUrl ?? string.Empty,
                    StatusUri = statusUri ?? string.Empty,
                    MaxPartySize = maxPartySize,
                    DisableSsl = disableSsl,
                };
                _servers.Add(entry);
                return entry;
            }
        }

        public void Select(ServerEntry entry)
        {
            if (entry == null)
                return;
            lock (_sync)
            {
                if (ReferenceEquals(_selected, entry))
                    return;
                _selected = entry;
            }
            try { SelectionChanged?.Invoke(); } catch { /* UI listener must never break selection */ }
        }

        public void SelectOfficial()
        {
            Select(_servers[0]);
        }
    }
}
