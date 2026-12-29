using System.Runtime.CompilerServices;

// Exposes Flock.Runtime internals (FlockAssetCache, etc.) to the test assemblies.
[assembly: InternalsVisibleTo("Flock.Tests.Editor")]
[assembly: InternalsVisibleTo("Flock.Tests.Support")]
[assembly: InternalsVisibleTo("Flock.Tests.PlayMode")]
// The settings window installs the playtest released with this exact version.
[assembly: InternalsVisibleTo("Flock.Editor")]
// The netcode adapter, shipped in this package, logs through the client's logger.
[assembly: InternalsVisibleTo("Flock.Multiplayer.Netcode")]
// The store purchase adapter, shipped in this package, logs and raises its events the way the client does.
[assembly: InternalsVisibleTo("Flock.Shop.UnityIap")]
// The playtest, released at this exact version, sends the player's access token when it starts a session.
[assembly: InternalsVisibleTo("Protokite.Playtest")]
// Its setup checks save a Game Version with the ID it was resolved to, as Flock > Settings does.
[assembly: InternalsVisibleTo("Protokite.Playtest.Editor")]
