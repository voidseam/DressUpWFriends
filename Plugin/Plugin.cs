using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DressUpWFriends.Plugin.Dressing;
using DressUpWFriends.Plugin.Ipc;
using DressUpWFriends.Plugin.Mods;
using DressUpWFriends.Plugin.Network;
using Dalamud.Game.ClientState.Objects.SubKinds;
using DressUpWFriends.Plugin.Windows;

namespace DressUpWFriends.Plugin;

// Punto de entrada: Dalamud crea esta clase al cargar el plugin y llama a Dispose al descargarlo.
// Los servicios con [PluginService] los rellena Dalamud automáticamente.
public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/dressup";

    [PluginService] private static IDalamudPluginInterface PluginInterface { get; set; } = null!;
    [PluginService] private static ICommandManager Commands { get; set; } = null!;
    [PluginService] private static IPluginLog Log { get; set; } = null!;
    [PluginService] private static IDataManager Data { get; set; } = null!;
    [PluginService] private static IObjectTable Objects { get; set; } = null!;
    [PluginService] private static IClientState ClientState { get; set; } = null!;
    [PluginService] private static IFramework Framework { get; set; } = null!;
    [PluginService] private static ITextureProvider Textures { get; set; } = null!;
    [PluginService] private static IKeyState Keys { get; set; } = null!;

    private readonly WindowSystem windows = new("DressUpWFriends");
    private readonly MainWindow mainWindow;

    private readonly PenumbraIpc penumbra;
    private readonly GlamourerIpc glamourer;
    // Glamourer avisa cuando termina de cambiar a alguien (automatización, diseño, set de equipo...).
    private Glamourer.Api.Helpers.EventSubscriber<nint, Glamourer.Api.Enums.StateFinalizationType>? glamourFinalized;
    private readonly CustomizePlusIpc customizePlus;
    private readonly Dresser dresser;
    private readonly Configuration config;
    private readonly PartnerLink link;
    private readonly CacheSettings cache;
    private readonly SettingsWindow settingsWindow;
    private bool wasReady;
    private readonly TransferNotifications transferNotifications;
    private readonly TemporaryMods temporaryMods;

    // Se llena en segundo plano; "volatile" para que el hilo de la UI vea el valor nuevo en cuanto esté listo.
    private volatile Catalogs? catalogs;
    private volatile ModCatalog? modCatalog;
    private int loadingMods; // 1 mientras se lee la lista de mods (evita lecturas dobles)

    public Plugin()
    {
        penumbra = new PenumbraIpc(PluginInterface);
        glamourer = new GlamourerIpc(PluginInterface);
        customizePlus = new CustomizePlusIpc(PluginInterface);
        config = PluginInterface.GetPluginConfig() as Configuration
            ?? new Configuration { ThemeName = SharedTheme.Find(PluginInterface.ConfigFile.DirectoryName) };
        dresser = new Dresser(glamourer, penumbra, customizePlus) { BringBackModsOnRevert = () => config.BringBackModsOnRevert };
        // La carpeta de los archivos de mods la elige el jugador: aquí solo se abre si ya la eligió.
        cache = new CacheSettings(config, () => PluginInterface.SavePluginConfig(config), penumbra, Log,
            Path.Combine(PluginInterface.GetPluginConfigDirectory(), "files"));
        var fileStore = cache.Store;
        temporaryMods = new TemporaryMods(config, () => PluginInterface.SavePluginConfig(config), penumbra);
        link = new PartnerLink(config, () => PluginInterface.SavePluginConfig(config), glamourer, customizePlus, dresser, penumbra, fileStore, temporaryMods, Log,
            LocalPlayer, NearbyPlayers);
        cache.Link = link;
        transferNotifications = new TransferNotifications(() => link.CancelTransfers());
        link.TransfersCancelled += transferNotifications.MarkCancelled;
        Framework.Update += OnFrameworkUpdate;
        ClientState.Logout += OnLogout;
        ClientState.ClassJobChanged += OnClassJobChanged;

        // La hoja de objetos del juego es grande: cargarla sin congelar el juego.
        Task.Run(() =>
        {
            try
            {
                var loaded = new Catalogs(GameData.LoadItems(Data), GameData.LoadDyes(Data));
                catalogs = loaded;
                Log.Information($"Loaded {loaded.Items.Count} wearable items and {loaded.Dyes.All.Count - 1} dyes.");
                ReloadMods();
            }
            catch (Exception e)
            {
                Log.Error(e, "Could not load game data.");
            }
        });

        mainWindow = new MainWindow(CheckDependencies, glamourer, penumbra, customizePlus, dresser, link, new RemoteDresser(link, customizePlus), () => catalogs, () => modCatalog, ReloadMods, LocalPlayerIndex,
            idx => Objects[idx]?.Address ?? 0, new LookSaver(glamourer, penumbra, dresser, temporaryMods), Log, Textures, ToggleSettings, config, cache);
        glamourFinalized = Glamourer.Api.IpcSubscribers.StateFinalized.Subscriber(PluginInterface, OnGlamourFinalized);
        windows.AddWindow(mainWindow);
        // El tema se llamaba "Morado Cyberpunk": quien lo tenía guardado sigue con el mismo.
        if (config.ThemeName == "Morado Cyberpunk") config.ThemeName = ThemePresets.Default.Name;
        Theme.Current = ThemePresets.Get(config.ThemeName);
        _ = Task.Run(() => { try { SignalRRelayTransport.WarmUp(); } catch (Exception) { } });
        settingsWindow = new SettingsWindow(link, config, () => PluginInterface.SavePluginConfig(config), cache);
        windows.AddWindow(settingsWindow);

        PluginInterface.UiBuilder.Draw += windows.Draw;
        PluginInterface.UiBuilder.Draw += transferNotifications.Draw;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainWindow;
        // El engranaje de /xlplugins abre la ventana de ajustes.
        PluginInterface.UiBuilder.OpenConfigUi += ToggleSettings;
        Commands.AddHandler(Command, new CommandInfo((_, _) => ToggleMainWindow())
        {
            HelpMessage = "Open DressUpWFriends.",
        });

        Log.Information("DressUpWFriends loaded.");
    }

    // Lee de Penumbra qué mods cambian ropa (en segundo plano: con muchos mods tarda un poco).
    private void ReloadMods()
    {
        if (catalogs is not { } loaded || Interlocked.Exchange(ref loadingMods, 1) == 1) return;
        Task.Run(() =>
        {
            try
            {
                var result = penumbra.LoadModCatalog(loaded.Items);
                modCatalog = result;
                link.ResendModList();
                Log.Information($"Found {result.Count} Penumbra mods that change gear.");
            }
            catch (Exception e)
            {
                modCatalog ??= ModCatalog.Empty;
                Log.Warning(e, "Could not read the Penumbra mod list.");
            }
            finally
            {
                Interlocked.Exchange(ref loadingMods, 0);
            }
        });
    }

    private IReadOnlyList<IpcStatus> CheckDependencies() =>
        [penumbra.Check(), glamourer.Check(), customizePlus.Check()];

    // Índice del personaje propio en la tabla de objetos del juego (null si no hay sesión).
    private static int? LocalPlayerIndex() => Framework.IsInFrameworkUpdateThread ? Objects.LocalPlayer?.ObjectIndex : null;

    private void ToggleMainWindow() => mainWindow.Toggle();
    private void ToggleSettings() => settingsWindow.Toggle();

    // La sesión con la pareja se atiende en el hilo del juego (Glamourer, Penumbra y C+ se llaman desde aquí).
    private readonly LogThrottle tickErrors = new(TimeSpan.FromMinutes(1));

    // Cambiaste de clase: la ventana vuelve a leer tu equipo y "Revert all" deja de lado las armas de antes.
    private void OnClassJobChanged(uint classJobId)
    {
        dresser.ClassChanged();
        mainWindow.ClassJobChanged();
    }

    // Glamourer terminó de cambiar a alguien: si eres tú, la ventana vuelve a leer tu equipo (por ejemplo,
    // la automatización que pone tu glamour después de cambiar de clase).
    private void OnGlamourFinalized(nint address, Glamourer.Api.Enums.StateFinalizationType _)
    {
        if (Framework.IsInFrameworkUpdateThread && Objects.LocalPlayer is { } me && me.Address != address) return;
        mainWindow.GlamourChanged();
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        // Las flechas las usa el combobox de prendas o mods: el juego no las recibe.
        if (mainWindow.ArrowsCaptured)
        {
            if (Keys[Dalamud.Game.ClientState.Keys.VirtualKey.DOWN]) mainWindow.QueueArrow(1);
            else if (Keys[Dalamud.Game.ClientState.Keys.VirtualKey.UP]) mainWindow.QueueArrow(-1);
            Keys[Dalamud.Game.ClientState.Keys.VirtualKey.UP] = false;
            Keys[Dalamud.Game.ClientState.Keys.VirtualKey.DOWN] = false;
        }
        temporaryMods.RemoveLeftovers();
        try { link.Tick(); }
        catch (Exception e)
        {
            if (tickErrors.ShouldLog(DateTime.UtcNow, out var skipped))
                Log.Warning(e, skipped > 0 ? $"Partner session error (and {skipped} more since the last one)." : "Partner session error.");
        }
        // Tu pareja se fue y llevas cosas suyas: la ventana se abre para ofrecer guardar el look.
        if (link.OfferSave && !mainWindow.IsOpen) mainWindow.IsOpen = true;
        // Abrir la ventana cuando tu pareja se conecta (ajuste).
        var ready = link.Ready;
        if (ready && !wasReady && config.OpenOnPartnerJoin) mainWindow.IsOpen = true;
        wasReady = ready;
        // Notificaciones de descarga/envío de mods, con barra (ajuste).
        var (files, bytes, sending, _) = link.TransferStatus;
        transferNotifications.Update(ready && config.ShowTransferNotifications, files, bytes, sending);
    }

    // Tu personaje (solo en tu PC: el nombre nunca se manda, solo una etiqueta cifrada de la sesión).
    // Fuera del hilo del juego (p. ej. al descargar el plugin) no se puede leer: se toma como "no hay".
    private static NearbyPlayer? LocalPlayer() =>
        Framework.IsInFrameworkUpdateThread && Objects.LocalPlayer is { } me ? ToNearby(me) : null;

    private static IEnumerable<NearbyPlayer> NearbyPlayers()
    {
        var me = Objects.LocalPlayer?.Address ?? 0;
        foreach (var obj in Objects)
            if (obj is IPlayerCharacter player && player.Address != me)
                yield return ToNearby(player);
    }

    private static NearbyPlayer ToNearby(IPlayerCharacter p) =>
        new(p.ObjectIndex, p.Address, p.Name.TextValue, (ushort)p.HomeWorld.RowId);

    // Al cerrar sesión: quitar los mods temporales y olvidar la foto (el siguiente personaje no debe recibirla).
    private void OnLogout(int type, int code)
    {
        link.Leave();
        dresser.Cleanup();
        temporaryMods.RemoveAll(); // los mods de tu pareja que no guardaste
    }

    // Corre la acción en el hilo del juego y espera un poco. Si el juego ya no avanza (se está cerrando),
    // se corre aquí mismo: lo que necesita al personaje simplemente se salta.
    private static void OnGameThread(Action action)
    {
        var started = 0;
        void Once()
        {
            if (Interlocked.Exchange(ref started, 1) == 0) action();
        }
        if (Framework.IsInFrameworkUpdateThread)
        {
            Once();
            return;
        }
        try
        {
            if (Framework.RunOnFrameworkThread(Once).Wait(TimeSpan.FromSeconds(3))) return;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Cleaning up on the game thread failed.");
        }
        try { Once(); }
        catch (Exception e) { Log.Warning(e, "Could not clean up everything."); }
    }

    public void Dispose()
    {
        Framework.Update -= OnFrameworkUpdate;
        transferNotifications.Dispose();
        // Dalamud descarga el plugin fuera del hilo del juego: salir de la sesión (y volver a tu look)
        // necesita leer a tu personaje, así que se hace en el hilo del juego si se puede.
        OnGameThread(() =>
        {
            link.Dispose();
            mainWindow.Shutdown();
            // Sin esto, los mods activados temporalmente seguirían activos hasta reiniciar el juego.
            dresser.Cleanup();
            temporaryMods.RemoveAll();
        });
        ClientState.Logout -= OnLogout;
        ClientState.ClassJobChanged -= OnClassJobChanged;
        glamourFinalized?.Dispose();
        Commands.RemoveHandler(Command);
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleSettings;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainWindow;
        PluginInterface.UiBuilder.Draw -= windows.Draw;
        PluginInterface.UiBuilder.Draw -= transferNotifications.Draw;
        windows.RemoveAllWindows();
    }
}
