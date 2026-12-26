using System;
using System.CodeDom.Compiler;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel.__Internals;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using MusicPlayer.Audio;
using MusicPlayer.DSP;
using MusicPlayer.Database;
using MusicPlayer.Library;
using MusicPlayer.Lyrics;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.Utilities;
using MusicPlayer.Views;
using TagLib;

namespace MusicPlayer.ViewModels;

public partial class MainViewModel : ViewModelBase
{
	private readonly PlaybackService _playback;

	private readonly DatabaseService _db;

	private readonly SettingsService _settings;

	private readonly MusicScanner _scanner;

	private readonly AlbumArtLoader _albumArt;

	private readonly ArtistImageService _artistImages;

	private readonly LyricsFileService _lyricsFiles;

	private readonly ILogger<MainViewModel> _logger;

	private readonly WindowsIntegrationService? _winIntegration;

	private (List<MusicTrack> Items, List<KeyValuePair<string, string>> CachedImages)? _preloadedArtistResult;
	private readonly BackgroundTaskRegistry _backgroundTaskRegistry;
	private readonly UiOperationTracker _uiOps;
	private readonly object _shutdownGate = new();
	private Task<ApplicationShutdownResult>? _shutdownTask;
	private readonly object _transientTimerGate = new();
	private readonly List<DispatcherTimer> _transientTimers = new();
	private readonly Dictionary<ToastItem, DispatcherTimer> _toastTimers = new();
	private ToastItem? _loadingToast;
	private ToastItem? _sleepToast;
	private const int MaxTransientToasts = 3;
	public ObservableCollection<ToastItem> Toasts { get; } = new();

	// Bounds for each shutdown stage. The total is finite and smaller than the
	// window-level fallback, so normal shutdown never reaches the fallback.
	internal TimeSpan UiOperationShutdownTimeout { get; set; } = TimeSpan.FromSeconds(5);
	internal TimeSpan BackgroundShutdownTimeout { get; set; } = TimeSpan.FromSeconds(5);
	internal TimeSpan AudioShutdownWaitTimeout { get; set; } = TimeSpan.FromSeconds(12);

	private DispatcherTimer? _lyricAdvanceTimer;
	private CancellationTokenSource? _lyricsLoadCts;
	private string? _lyricsLoadTrackPath;
	private string? _lyricsResolvedTrackPath;
	private long _lyricsLoadGeneration;

	private string _currentArtistName = string.Empty;

	private string _artistDetailActiveTab = "tracks";

	private int _artistAlbumCount;

	private int _artistTrackCount;
	private string _currentView = "home";
	private bool _isDrawerOpen;
	// Silent rapid-click guard for the sidebar toggle: while a toggle
	// transition is in flight (~260ms), extra toggles are ignored BEFORE
	// IsDrawerOpen mutates, so state and drawer animation can never desync.
	private bool _isSidebarToggleBusy;
	private DispatcherTimer? _sidebarToggleUnlockTimer;
	private bool _showMiniPlayer = true;
	private bool _showFullPlayer;
	private bool _showEqualizer;
	private bool _showPlaylistsOverlay;
	private bool _showSoundEffects;
	private bool _showLyrics;
	private bool _showSettings;
	private bool _showQueue;
	private bool _showPlaylistDetail;
	private bool _showNewPlaylistOverlay;
	private string _newPlaylistName = "My Playlist";
	private bool _showRenamePlaylistOverlay;
	private string _renamePlaylistName = string.Empty;
	private PlaylistViewModel? _renamingPlaylist;
	private string _statusBarMessage = string.Empty;
	private long _themeApplyGeneration;
	private System.Threading.Tasks.TaskCompletionSource<bool>? _themeApplyTcs;
	private readonly object _themeApplyTcsLock = new();
	private CancellationTokenSource? _navigationCts;

	private CancellationToken BeginNavigationToken()
	{
		var prev = Interlocked.Exchange(ref _navigationCts, new CancellationTokenSource());
		try { prev?.Cancel(); } catch (ObjectDisposedException) { }
		try { prev?.Dispose(); } catch (ObjectDisposedException) { }
		return _navigationCts.Token;
	}
	private bool _isStatusBarVisible;
	private bool _isStatusBarHiddenLinkVisible;
	private bool _isStatusBarLoading;
	private int _currentPlaylistId;
	private Playlist? _currentPlaylist;
	private string _searchQuery = string.Empty;
	private bool _isSearching;
	private bool _isWindowMaximized;
	private string _librarySortOrder = "date_added";
	private string _selectedLibraryTab = "songs";
	private bool _isSelectMode;
	private bool _isSongsSectionCollapsed;
	private MusicTrack? _bottomSheetTrack;
	private bool _showTrackInfo;
	private bool _showSortMenu;
	private bool _showLyricsSettings;
	private bool _showLyricsSpeedPanel;
	private MusicTrack? _currentTrack;
	private bool _isPlaying;
	private TimeSpan _position;
	private TimeSpan _duration;
	private float _volume = 0.8f;
	private float _previousVolumeBeforeMute = 80f;
	private float _balance;
	private float _speed = 1f;
	private float _pitch;
	private bool _isFavorite;
	private bool _shuffleEnabled;
	private PlayMode _playMode = PlayMode.LoopAll;
	private CurrentlyPlayingPage _currentlyPlayingPage;
	private string _currentLyricText = string.Empty;
	private int _currentLyricIndex = -1;
	private string _lyricsSourcePath = string.Empty;
	private bool _isScanning;
	private bool _isInitializing = true;
	private int _scanProgress;
	private string _scanStatus = string.Empty;
	private EqPreset _currentEqPreset = EqPreset.Presets[0];
	private bool _eqEnabled = true;
	private float _band0;
	private float _band1;
	private float _band2;
	private float _band3;
	private float _band4;
	private float _band5;
	private float _band6;
	private float _band7;
	private float _band8;
	private float _band9;
	private float _preampDb;
	private float _bassBoostStrength;
	private bool _bassBoostEnabled;
	private float _virtualizerStrength;
	private bool _virtualizerEnabled;
	private ReverbPreset _reverbPreset;
	private bool _reverbEnabled;
	private bool _loudnessEnabled;
	private float _loudnessGain;
	private int _currentSoundEffect = -1;
	private float _soundEffectIntensity = 1f;

	private CancellationTokenSource? _searchCts;

	private readonly Stack<string> _viewHistory = new Stack<string>();

	internal bool _navigatedFromFullPlayer;

	private bool _isSyncingSpeedText;

	private bool _isSyncingPitchText;

	private string _currentTab = "songs";

	// Tracks whether the data for the currently displayed tab/view has finished
	// loading. A tab that has never completed a load is "Loading", so an empty
	// collection during loading is NOT treated as a genuinely empty library.
	private readonly TabLoadingStateTracker _tabLoading = new();

	private bool _isMagicSoundOn;
	private PlaylistViewModel? _selectedPlaylistForEdit;
	private BulkObservableCollection<MusicTrack> _playlistEditTracks = new BulkObservableCollection<MusicTrack>();
	private MusicTrack? _editingTrack;
	private string _editTitle = string.Empty;
	private string _editArtist = string.Empty;
	private string _editAlbum = string.Empty;
	private string _albumSearchQuery = string.Empty;
	private string _albumArtStatus = string.Empty;

	private string _lrcEditText = string.Empty;
	private bool _lrcEditShowValidation;

	private string _lrcEditPath = string.Empty;

	private bool _lrcEditAutoCreated;
	private string _selectedTheme = "Dark";
	private string _selectedWallpaperCategory = "All";
	private string _backgroundImagePath = "pack://application:,,,/wallpaper/defaut/bg_005.png";
	private double _wallpaperBlur = 0.0;
	private double _wallpaperAlpha = 51.0;
	private string _themeEditWallpaperPath = string.Empty;
	private double _themeEditBlur = 0.0;
	private System.Windows.Threading.DispatcherTimer? _themeEditBlurTimer;
	private double _themeEditAlpha = 51.0;
	private bool _isStatusBarLyricsEnabled;

	private CancellationTokenSource? _sleepTimerCts;
	private int _sleepTimerSelectedMinutes;
	private int _sleepTimerManualMinutes = 15;
	private bool _isManualSleepTimer;
	private bool _sleepTimerPlayToEnd;
	private System.Windows.Threading.DispatcherTimer? _sleepTimerTicker;
	private DateTime? _sleepTimerEndTime;
	private string _sleepTimerStatus = string.Empty;
	private string _sleepTimerAfterAction = "Pause";
	private string _sleepTimerRemainingText = string.Empty;
	private bool _sleepTimerWaitingForTrackEnd;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<object?>? setPlayingPageCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? toggleDrawerCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? closeDrawerCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openFullPlayerCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? closeFullPlayerCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? goBackCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? playPauseCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? stopCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? nextCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? previousCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<object?>? playFileCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<object?>? playFilesCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<object?>? seekRelativeCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string>? setSpeedPresetCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? resetSpeedPitchCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<object?>? toggleSoundEffectCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<EqPreset?>? selectEqPresetCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? toggleShuffleCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? toggleRepeatCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? toggleFavoriteCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private AsyncRelayCommand? shuffleAllCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? toggleSelectModeCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? playTrackCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<HomeCard?>? homeCardClickCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string>? navigateCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? showEqualizerPanelCommand;

	private RelayCommand? resetEqualizerCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? showSoundEffectsPanelCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? showLyricsPanelCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? showSettingsPanelCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? showQueuePanelCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string>? switchArtistDetailTabCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? playArtistCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? shuffleArtistCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? addArtistToQueueCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? playAlbumCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? shuffleAlbumCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? addAlbumToQueueCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? playPlaylistDetailCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? shufflePlaylistDetailCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? playGenreDetailCommand;
	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? shuffleGenreDetailCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? addPlaylistDetailToQueueCommand;
	private RelayCommand<MusicTrack?>? removeTrackFromPlaylistCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private AsyncRelayCommand? addManagedFolderCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private AsyncRelayCommand<FolderItem?>? removeManagedFolderCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? navigateToPlaylistsCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? toggleSearchCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? toggleMuteCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? searchCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<PlaylistViewModel?>? playPlaylistCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string?>? createPlaylistCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? addToQueueCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? removeFromQueueCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? clearQueueCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? moveQueueUpCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? moveQueueDownCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? playQueueTrackCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? saveQueueAsPlaylistCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<LyricLine?>? seekToLyricCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openHiddenFoldersCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? addHiddenFolderDialogCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<HiddenFolder?>? removeHiddenFolderCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openHiddenFilesCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? unhideTrackCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? hideTrackCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? unhideAllTracksCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? addHiddenFilesDialogCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openScanSettingsCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? addScanFolderDialogCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string?>? removeScanFolderCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private AsyncRelayCommand? openDuplicateFinderCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? deleteDuplicateCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private AsyncRelayCommand? openDeletedMusicCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? removeDeletedTrackCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? clearAllDeletedCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private AsyncRelayCommand? openMusicSelectCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private AsyncRelayCommand? openMusicSetEditCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openPlaylistEditCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<PlaylistViewModel?>? movePlaylistUpCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<PlaylistViewModel?>? movePlaylistDownCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openPlaylistSelectCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<PlaylistViewModel?>? selectPlaylistForAddCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<PlaylistViewModel?>? deletePlaylistCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<(PlaylistViewModel vm, string newName)>? renamePlaylistCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? openEditTagsCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? saveEditTagsCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openBatchEditCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string?>? batchSetArtistCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openAlbumGetterCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? searchAlbumArtCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openAlbumSaveCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? saveAlbumArtCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openAudioEditorCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openLrcEditCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? saveLrcEditCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openSleepTimerCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string?>? setSleepTimerCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? cancelSleepTimerCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? openTrackInfoCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? closeTrackInfoCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? toggleSortMenuCommand;
	private RelayCommand? openSortMenuCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string?>? selectSortOptionCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private AsyncRelayCommand? refreshMetadataCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? toggleSongsSectionCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? toggleTrackFavoriteCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? playNextCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? enqueueCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? setRingtoneCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? trimAudioCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? shareTrackCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<MusicTrack?>? deleteTrackFromLibraryCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private AsyncRelayCommand? openLyricListCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string?>? bindLyricFileCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openStatusBarLyricsCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openThemeGalleryCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string?>? applyThemeCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand? openThemeEditorCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<WallpaperItem?>? selectWallpaperCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string?>? selectWallpaperCategoryCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string?>? openGenreTracksCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<string?>? openFolderTracksCommand;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	private RelayCommand<object?>? setOutputDeviceCommand;

	public SettingsService Settings => _settings;

	public BulkObservableCollection<MusicTrack> Tracks { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> Albums { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> Artists { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> Genres { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<FolderItem> Folders { get; } = new BulkObservableCollection<FolderItem>();


	public BulkObservableCollection<MusicTrack> FolderDetailTracks { get; } = new BulkObservableCollection<MusicTrack>();

	/// <summary>Immediate subfolders of the folder currently open in Folder Details.</summary>
	public ObservableCollection<FolderItem> FolderDetailSubfolders { get; } = new ObservableCollection<FolderItem>();

	/// <summary>Breadcrumb trail (Added Folders › … › current) for Folder Details.</summary>
	public ObservableCollection<FolderCrumb> FolderBreadcrumbs { get; } = new ObservableCollection<FolderCrumb>();

	private bool _showHiddenInFolders;
	public bool ShowHiddenInFolders
	{
		get => _showHiddenInFolders;
		set
		{
			if (!SetProperty(ref _showHiddenInFolders, value)) return;
			if (IsAllSongsFolderDrilled && _allSongsFolderPath is { Length: > 0 } drilledPath)
				LoadFolderDetail(drilledPath);
			else if (string.Equals(CurrentView, "folder_detail", StringComparison.OrdinalIgnoreCase)
				&& FolderBreadcrumbs.LastOrDefault()?.Path is { Length: > 0 } currentPath)
				LoadFolderDetail(currentPath);
		}
	}

	// In-tab folder drill for All Songs → Folders: the path lives here while
	// CurrentView stays "songs", so the header/tab strip never leave All Songs.
	private string? _allSongsFolderPath;
	// Drill requested but not yet published: the Folders-tab display flips
	// to this path only inside the same dispatcher operation that replaces
	// the detail collections, so no frame ever renders stale/empty rows
	// against the new container (first-track / entry flashes).
	private string? _pendingAllSongsFolderPath;
	// While publishing a folder load, collection handlers must not rebuild
	// the unified rows per change: one refresh at the end of the publish.
	private bool _suppressFolderDetailUnifiedRefresh;
	public string? AllSongsFolderPath => _allSongsFolderPath;
	public bool IsAllSongsFolderDrilled => !string.IsNullOrEmpty(_allSongsFolderPath);
	public bool IsAllSongsFoldersTabActive =>
		string.Equals(CurrentView, "songs", StringComparison.OrdinalIgnoreCase)
		&& string.Equals(CurrentTab, "folders", StringComparison.OrdinalIgnoreCase);

	/// <summary>What the Folders tab lists: the managed roots at rest, the
	/// drilled folder's unified rows (subfolders + tracks) after a drill.</summary>
	public System.Collections.IEnumerable FoldersTabDisplayItems =>
		IsAllSongsFolderDrilled ? FolderDetailUnifiedRows : Folders;

	public void OpenFolderInAllSongsTab(string path)
	{
		if (string.IsNullOrWhiteSpace(path)) return;
		// Do NOT flip the display source yet: FolderDetailUnifiedRows still
		// holds the previous folder's rows until the async load publishes.
		// The publish operation activates the drill atomically (see
		// LoadFolderDetailAsync), so the selector never evaluates a stale
		// track against the new container and no empty frame precedes it.
		_pendingAllSongsFolderPath = path;
		LoadFolderDetail(path);
	}

	public void CloseAllSongsFolderDrill()
	{
		_pendingAllSongsFolderPath = null;
		if (_allSongsFolderPath == null) return;
		_allSongsFolderPath = null;
		OnPropertyChanged(nameof(AllSongsFolderPath));
		OnPropertyChanged(nameof(IsAllSongsFolderDrilled));
		OnPropertyChanged(nameof(FoldersTabDisplayItems));
	}

	private RelayCommand? _allSongsFolderUpCommand;
	public IRelayCommand AllSongsFolderUpCommand => _allSongsFolderUpCommand ??= new RelayCommand(AllSongsFolderUp);

	private void AllSongsFolderUp()
	{
		if (!IsAllSongsFolderDrilled) return;
		if (FolderBreadcrumbs.Count >= 2 && FolderBreadcrumbs[^2].Path is { Length: > 0 } parent)
			OpenFolderInAllSongsTab(parent);
		else
			CloseAllSongsFolderDrill();
	}

	private RelayCommand? _toggleShowHiddenInFoldersCommand;
	public IRelayCommand ToggleShowHiddenInFoldersCommand => _toggleShowHiddenInFoldersCommand ??= new RelayCommand(() => ShowHiddenInFolders = !ShowHiddenInFolders);

	// True while a Folders detail view is showing hidden files: Hide must keep
	// the row visible (dimmed at 0.45 / non-playable) and refresh in place,
	// never remove it until a manual refresh.
	private bool KeepHiddenTracksInFolderView =>
		ShowHiddenInFolders
		&& (string.Equals(CurrentView, "folder_detail", StringComparison.OrdinalIgnoreCase)
			|| (IsAllSongsFoldersTabActive && IsAllSongsFolderDrilled));

	private void ReloadFolderDetailInPlace()
	{
		if (!ShowHiddenInFolders) return;
		// Inside All Songs → Folders the drill path is authoritative (the
		// breadcrumb trail alone would also work, but the drilled path is
		// the in-tab state itself).
		if (IsAllSongsFoldersTabActive && _allSongsFolderPath is { Length: > 0 } drilledPath)
		{
			LoadFolderDetail(drilledPath);
			return;
		}
		if (string.Equals(CurrentView, "folder_detail", StringComparison.OrdinalIgnoreCase)
			&& FolderBreadcrumbs.LastOrDefault()?.Path is { Length: > 0 } currentPath)
			LoadFolderDetail(currentPath);
	}

	private RelayCommand? _navigateFolderUpCommand;
	public IRelayCommand NavigateFolderUpCommand => _navigateFolderUpCommand ??= new RelayCommand(NavigateFolderUp);

	private void NavigateFolderUp()
	{
		if (!string.Equals(CurrentView, "folder_detail", StringComparison.OrdinalIgnoreCase)) return;
		if (FolderBreadcrumbs.Count >= 2)
		{
			var parent = FolderBreadcrumbs[^2];
			if (!string.IsNullOrWhiteSpace(parent.Path))
			{
				NavigateToFolder(parent.Path);
				return;
			}
		}
		Navigate("folders");
	}

	/// <summary>Subfolders visible in Grid View after the active search/sort.</summary>
	public BulkObservableCollection<FolderItem> FolderDetailVisibleSubfolders { get; } = new BulkObservableCollection<FolderItem>();

	public bool HasVisibleFolderDetailSubfolders => FolderDetailVisibleSubfolders.Count > 0;

	public sealed record FolderCrumb(string Name, string? Path, bool ShowChevron, bool IsCurrent = false);

	/// <summary>Unified Folder Details list rows: subfolders (FolderItem)
	/// first, then the displayed tracks (MusicTrack). Search and sort apply
	/// to both segments; the track table binds to this in List View.</summary>
	public BulkObservableCollection<object> FolderDetailUnifiedRows { get; } = new BulkObservableCollection<object>();

	private void RefreshFolderDetailUnifiedRows()
	{
		string query = IsSearchActive ? SearchQuery.Trim() : string.Empty;
		var folders = FolderDetailSubfolders.Where(folder =>
			query.Length == 0 || (!string.IsNullOrEmpty(folder.Name) && folder.Name.Contains(query, StringComparison.OrdinalIgnoreCase)));
		var orderedFolders = IsLibrarySortDescending
			? folders.OrderByDescending(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase)
			: folders.OrderBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase);

		var rows = new List<object>();
		foreach (var folder in orderedFolders) rows.Add(folder);
		foreach (var track in DisplayedFolderDetailTracks) rows.Add(track);

		FolderDetailUnifiedRows.ReplaceAll(rows);
		FolderDetailVisibleSubfolders.ReplaceAll(orderedFolders.ToList());
		OnPropertyChanged("HasNoSearchResults");
		OnPropertyChanged("HasFolderDetailSubfolders");
		OnPropertyChanged("HasVisibleFolderDetailSubfolders");
		OnPropertyChanged("HasDisplayedFolderDetailTracks");
	}

	public bool HasFolderDetailSubfolders => FolderDetailSubfolders.Count > 0;

	public bool HasDisplayedFolderDetailTracks => DisplayedFolderDetailTracks.Count > 0;

	private bool _canAddFolderAtCurrentLevel = true;
	/// <summary>False inside an added folder's subfolder: adding a new library
	/// root only makes sense at the root level.</summary>
	public bool CanAddFolderAtCurrentLevel
	{
		get => _canAddFolderAtCurrentLevel;
		private set
		{
			if (_canAddFolderAtCurrentLevel == value) return;
			_canAddFolderAtCurrentLevel = value;
			OnPropertyChanged("CanAddFolderAtCurrentLevel");
		}
	}


	public ConcurrentDictionary<string, string> ArtistImages { get; } = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);


	public ConcurrentDictionary<string, ImageSource> ArtistImageCache { get; } = new ConcurrentDictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);


	// Canonical album cover per album name (global scope — see
	// DatabaseService.PickCanonicalTrack). Rebuilt on every artist-detail load
	// BEFORE the album cards are published, so card bindings resolve instantly
	// on the UI thread with no DB access. Key = trimmed album name.
	public ConcurrentDictionary<string, MusicTrack> AlbumCoverTracks { get; } = new ConcurrentDictionary<string, MusicTrack>(StringComparer.OrdinalIgnoreCase);


	public BulkObservableCollection<MusicTrack> ArtistDetailTracks { get; } = new BulkObservableCollection<MusicTrack>();

	public ObservableCollection<string> ArtistDetailTabs { get; } = new ObservableCollection<string>();

	public BulkObservableCollection<MusicTrack> GenreDetailTracks { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> ArtistAlbums { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> FilteredArtists { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> FilteredAlbums { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> FilteredGenres { get; } = new BulkObservableCollection<MusicTrack>();


	public bool IsSearchActive
	{
		get
		{
			if (IsSearching)
			{
				return !string.IsNullOrWhiteSpace(SearchQuery);
			}
			return false;
		}
	}

	public IEnumerable<MusicTrack> DisplayedArtists
	{
		get
		{
			if (!IsSearchActive)
			{
				return Artists;
			}
			return FilteredArtists;
		}
	}

	public IEnumerable<MusicTrack> DisplayedAlbums
	{
		get
		{
			if (!IsSearchActive)
			{
				return Albums;
			}
			return FilteredAlbums;
		}
	}

	public IEnumerable<MusicTrack> DisplayedGenres
	{
		get
		{
			if (!IsSearchActive)
			{
				return Genres;
			}
			return FilteredGenres;
		}
	}

	private string _currentFolderName = string.Empty;
	public string CurrentFolderName
	{
		get => _currentFolderName;
		set
		{
			if (_currentFolderName != value)
			{
				_currentFolderName = value;
				OnPropertyChanged("CurrentFolderName");
				OnPropertyChanged("CurrentPageTitle");
				OnPropertyChanged("CurrentTrackListTitle");
			}
		}
	}

	private string _currentGenreName = string.Empty;
	public string CurrentGenreName
	{
		get => _currentGenreName;
		set
		{
			if (_currentGenreName != value)
			{
				_currentGenreName = value;
				OnPropertyChanged("CurrentGenreName");
				OnPropertyChanged("CurrentPageTitle");
			}
		}
	}

	public string GenreDetailDurationText
	{
		get
		{
			var total = TimeSpan.FromMilliseconds(Math.Max(0, GenreDetailTracks.Sum(t => t.Duration)));
			return total.TotalHours >= 1 ? $"{(int)total.TotalHours} h {total.Minutes} min" : $"{(int)total.TotalMinutes} min";
		}
	}

	public string CurrentArtistName
	{
		get
		{
			return _currentArtistName;
		}
		set
		{
			if (_currentArtistName != value)
			{
				_currentArtistName = value;
				OnPropertyChanged("CurrentArtistName");
				OnPropertyChanged("CurrentPageTitle");
			}
		}
	}

	public string ArtistDetailActiveTab
	{
		get
		{
			return _artistDetailActiveTab;
		}
		set
		{
			if (_artistDetailActiveTab != value)
			{
				_artistDetailActiveTab = value;
				OnPropertyChanged("ArtistDetailActiveTab");
				OnPropertyChanged("IsArtistDetailAlbumsTab");
				OnPropertyChanged("IsArtistDetailTracksTab");
			}
		}
	}

	public bool IsArtistDetailAlbumsTab => ArtistDetailActiveTab == "albums";

	public bool IsArtistDetailTracksTab => ArtistDetailActiveTab == "tracks";

	public int ArtistAlbumCount
	{
		get
		{
			return _artistAlbumCount;
		}
		set
		{
			if (_artistAlbumCount != value)
			{
				_artistAlbumCount = value;
				OnPropertyChanged("ArtistAlbumCount");
				OnPropertyChanged("ArtistDetailStats");
				UpdateArtistDetailTabs();
			}
		}
	}

	public int ArtistTrackCount
	{
		get
		{
			return _artistTrackCount;
		}
		set
		{
			if (_artistTrackCount != value)
			{
				_artistTrackCount = value;
				OnPropertyChanged("ArtistTrackCount");
				OnPropertyChanged("ArtistDetailStats");
				UpdateArtistDetailTabs();
			}
		}
	}

	private void UpdateArtistDetailTabs()
	{
		ArtistDetailTabs.Clear();
		ArtistDetailTabs.Add($"Tracks {ArtistTrackCount}");
		ArtistDetailTabs.Add($"Albums {ArtistAlbumCount}");
		OnPropertyChanged(nameof(ArtistDetailTabs));
	}

	public string ArtistDetailStats => $"{ArtistAlbumCount} album{((ArtistAlbumCount != 1) ? "s" : "")} & {ArtistTrackCount} track{((ArtistTrackCount != 1) ? "s" : "")}";

	public string ArtistCollage1 { get; set; } = string.Empty;


	public string ArtistCollage2 { get; set; } = string.Empty;


	public string ArtistCollage3 { get; set; } = string.Empty;


	public string ArtistCollage4 { get; set; } = string.Empty;


	public BulkObservableCollection<MusicTrack> AlbumDetailTracks { get; } = new BulkObservableCollection<MusicTrack>();


	private string _currentAlbumName = string.Empty;
	public string CurrentAlbumName
	{
		get => _currentAlbumName;
		set
		{
			if (_currentAlbumName != value)
			{
				_currentAlbumName = value;
				OnPropertyChanged("CurrentAlbumName");
				OnPropertyChanged("CurrentPageTitle");
			}
		}
	}

	public string CurrentAlbumArtist { get; set; } = string.Empty;

	public BulkObservableCollection<MusicTrack> PlaylistDetailTracks { get; } = new BulkObservableCollection<MusicTrack>();

	private string _currentPlaylistName = string.Empty;
	public string CurrentPlaylistName
	{
		get => _currentPlaylistName;
		set
		{
			if (_currentPlaylistName != value)
			{
				_currentPlaylistName = value;
				OnPropertyChanged("CurrentPlaylistName");
				OnPropertyChanged("CurrentPageTitle");
			}
		}
	}

	public int PlaylistDetailTrackCount { get; set; }

	/// <summary>"N songs · total time" summary shown in the playlist hero; set by RefreshPlaylistDetailMeta.</summary>
	public string PlaylistDetailMeta { get; set; } = string.Empty;

	private void RefreshPlaylistDetailMeta()
	{
		long total = 0;
		for (int i = 0; i < PlaylistDetailTracks.Count; i++)
			total += PlaylistDetailTracks[i].Duration;
		int count = PlaylistDetailTracks.Count;
		TimeSpan span = TimeSpan.FromMilliseconds(total);
		string length = span.TotalMinutes < 1
			? $"{(int)span.TotalSeconds} sec"
			: span.TotalHours >= 1
				? $"{(int)span.TotalHours} hr {span.Minutes} min"
				: $"{(int)span.TotalMinutes} min";
		PlaylistDetailMeta = count == 0 ? "0 songs" : $"{count} song{(count == 1 ? "" : "s")} · {length}";
		OnPropertyChanged("PlaylistDetailMeta");
	}


	public string CurrentAlbumYear { get; set; } = string.Empty;


	public string CurrentAlbumArtPath { get; set; } = string.Empty;


	public MusicTrack? CurrentAlbumArtTrack { get; set; }

	public int AlbumDetailTrackCount { get; set; }

	public MusicTrack? MoreOptionsContextTrack { get; set; }

	public BulkObservableCollection<MusicTrack> Queue { get; } = new BulkObservableCollection<MusicTrack>();

	private string _queueSummaryText = "Queue is empty";
	public string QueueSummaryText
	{
		get => _queueSummaryText;
		private set
		{
			if (_queueSummaryText == value) return;
			_queueSummaryText = value;
			OnPropertyChanged(nameof(QueueSummaryText));
		}
	}

	private void UpdateQueueSummary()
	{
		if (Queue.Count == 0)
		{
			QueueSummaryText = "Queue is empty";
			return;
		}
		long totalMs = 0;
		foreach (MusicTrack t in Queue)
			totalMs += t.Duration;
		var ts = TimeSpan.FromMilliseconds(totalMs);
		string dur = totalMs > 0
			? $"{Math.Max(1, (int)ts.TotalMinutes)} min"
			: "";
		QueueSummaryText = $"{Queue.Count} song{(Queue.Count == 1 ? "" : "s")}" + (dur.Length > 0 ? $" • {dur}" : "");
	}

	private string _queueFilterText = string.Empty;
	public string QueueFilterText
	{
		get => _queueFilterText;
		set
		{
			if (_queueFilterText != value)
			{
				_queueFilterText = value;
				OnPropertyChanged(nameof(QueueFilterText));
				ApplyQueueFilter();
			}
		}
	}

	public void ApplyQueueFilter()
	{
		try
		{
			var view = System.Windows.Data.CollectionViewSource.GetDefaultView(Queue);
			if (view == null) return;
			if (string.IsNullOrWhiteSpace(_queueFilterText))
			{
				view.Filter = null;
			}
			else
			{
				var filter = _queueFilterText.Trim();
				view.Filter = obj =>
				{
					if (obj is MusicTrack track)
					{
						return (track.Title?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
						       (track.Artist?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
						       (track.Album?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);
					}
					return false;
				};
			}
		}
		catch { }
	}

	public event Action? ScrollToCurrentTrackRequested;
	public void RequestScrollToCurrentTrack()
	{
		ScrollToCurrentTrackRequested?.Invoke();
	}

	public BulkObservableCollection<MusicTrack> SearchResults { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> FavoriteTracks { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> RecentPlayTracks { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> RecentAddTracks { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> MostPlayedTracks { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<PlaylistViewModel> Playlists { get; } = new BulkObservableCollection<PlaylistViewModel>();


	public ObservableCollection<LyricLine> Lyrics { get; } = new ObservableCollection<LyricLine>();


	public ObservableCollection<HomeCard> HomeCards { get; } = new ObservableCollection<HomeCard>();


	public ObservableCollection<EqPreset> EqPresets { get; } = new ObservableCollection<EqPreset>();


	public ObservableCollection<LibrarySortOption> LibrarySortOptions { get; } = new ObservableCollection<LibrarySortOption>
	{
		new LibrarySortOption("title_az", "A-Z"),
		new LibrarySortOption("title_za", "Z-A"),
		new LibrarySortOption("year", "Year"),
		new LibrarySortOption("artist", "Artist"),
		new LibrarySortOption("album", "Album"),
		new LibrarySortOption("folder", "Folder"),
		new LibrarySortOption("date_added", "Date added"),
		new LibrarySortOption("size", "Size"),
		new LibrarySortOption("duration", "Duration"),
		new LibrarySortOption("random", "Random"),
		new LibrarySortOption("reverse", "Reverse")
	};


	public int LyricsFontSize
	{
		get
		{
			return _settings.LyricsFontSize;
		}
		set
		{
			_settings.LyricsFontSize = value;
			OnPropertyChanged("LyricsFontSize");
			OnPropertyChanged("LyricsFontSizeLabel");
		}
	}

	public string LyricsFontSizeLabel => $"{LyricsFontSize}";

	public string LyricsColor
	{
		get
		{
			return _settings.LyricsColor;
		}
		set
		{
			_settings.LyricsColor = value;
			OnPropertyChanged("LyricsColor");
		}
	}

	public string LyricsFontStyle
	{
		get
		{
			return _settings.LyricsFontStyle;
		}
		set
		{
			_settings.LyricsFontStyle = value;
			OnPropertyChanged("LyricsFontStyle");
		}
	}

	public bool DesktopLyricsToggle
	{
		get
		{
			return _settings.ShowDesktopLyrics;
		}
		set
		{
			_settings.ShowDesktopLyrics = value;
			OnPropertyChanged("DesktopLyricsToggle");
			OnPropertyChanged("IsDesktopLyricsVisible");
		}
	}

	public int SleepTimerManualMinutes
	{
		get => _sleepTimerManualMinutes;
		set
		{
			if (value < 1) value = 1;
			if (value > 999) value = 999;
			if (_sleepTimerManualMinutes == value) return;
			_sleepTimerManualMinutes = value;
			OnPropertyChanged(nameof(SleepTimerManualMinutes));
			OnPropertyChanged(nameof(IsManualSleepTimerActive));
			OnPropertyChanged(nameof(SleepTimerPresetMinutes));
		}
	}

	public bool SleepTimerPlayToEnd
	{
		get => _sleepTimerPlayToEnd;
		set
		{
			if (_sleepTimerPlayToEnd == value) return;
			_sleepTimerPlayToEnd = value;
			OnPropertyChanged(nameof(SleepTimerPlayToEnd));
		}
	}

	public int SleepTimerSelectedMinutes
	{
		get => _sleepTimerSelectedMinutes;
		private set
		{
			if (_sleepTimerSelectedMinutes == value) return;
			_sleepTimerSelectedMinutes = value;
			OnPropertyChanged(nameof(SleepTimerSelectedMinutes));
			OnPropertyChanged(nameof(IsManualSleepTimerActive));
			OnPropertyChanged(nameof(SleepTimerPresetMinutes));
		}
	}

	public bool IsManualSleepTimerActive => _isManualSleepTimer && _sleepTimerSelectedMinutes > 0;

	public int SleepTimerPresetMinutes => _isManualSleepTimer ? -1 : _sleepTimerSelectedMinutes;

	public string SleepTimerStatus
	{
		get => _sleepTimerStatus;
		private set
		{
			if (_sleepTimerStatus == value) return;
			_sleepTimerStatus = value;
			OnPropertyChanged(nameof(SleepTimerStatus));
		}
	}

	public string SleepTimerAfterAction
	{
		get => _sleepTimerAfterAction;
		set
		{
			if (_sleepTimerAfterAction == value) return;
			_sleepTimerAfterAction = value;
			OnPropertyChanged(nameof(SleepTimerAfterAction));
		}
	}

	public string SleepTimerRemainingText
	{
		get => _sleepTimerRemainingText;
		private set
		{
			if (_sleepTimerRemainingText == value) return;
			_sleepTimerRemainingText = value;
			OnPropertyChanged(nameof(SleepTimerRemainingText));
			SyncSleepToastCore(value);
		}
	}

	private static string FormatSleepTimerRemaining(TimeSpan rem)
	{
		if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
		return rem.TotalHours >= 1
			? $"{(int)rem.TotalHours}:{rem.Minutes:D2}:{rem.Seconds:D2}"
			: $"{(int)rem.TotalMinutes:D2}:{rem.Seconds:D2}";
	}

	public double LyricsSpeedOffset
	{
		get
		{
			return _settings.LyricsSpeedOffset;
		}
		set
		{
			_settings.LyricsSpeedOffset = value;
			OnPropertyChanged("LyricsSpeedOffset");
			OnPropertyChanged("LyricsSpeedLabel");
			// Re-evaluate the active line right away so the change is visible
			// without waiting for the next position tick.
			RefreshLyricHighlight();
		}
	}

	public string LyricsSpeedLabel
	{
		get
		{
			if (LyricsSpeedOffset != 0.0)
			{
				return $"{LyricsSpeedOffset:+0.0;-0.0}S";
			}
			return "Normal";
		}
	}

	public int CurrentPlayingTrackId => CurrentTrack?.Id ?? (-1);

	public bool IsAlbumArtPage => CurrentlyPlayingPage == CurrentlyPlayingPage.AlbumArt;

	public bool IsLyricsPage => CurrentlyPlayingPage == CurrentlyPlayingPage.Lyrics;

	public bool IsVisualizerPage => CurrentlyPlayingPage == CurrentlyPlayingPage.Visualizer;

	public bool IsForwardBackwardVisible => _settings.ShowForwardBackward;

	public bool IsShuffleButtonVisible => _settings.ShowShuffleButton;

	public double SeekDuration => _settings.TimeForwardBackward;

	public bool IsDesktopLyricsVisible => _settings.ShowDesktopLyrics;

	public bool IsLyricsVisible => _settings.ShowLyrics;

	public bool ClickAddQueueEnabled => _settings.ClickAddQueue;

	public string PlaylistAddPositionMode
	{
		get
		{
			if (_settings.PlaylistAddPosition != 0)
			{
				return "End";
			}
			return "Top";
		}
	}

	public string PlaylistTrackLimitDisplay
	{
		get
		{
			if (_settings.PlaylistTrackLimit != 0)
			{
				return _settings.PlaylistTrackLimit.ToString();
			}
			return "No limit";
		}
	}

	public double PlaybackProgress
	{
		get
		{
			if (!(Duration.TotalSeconds > 0.0))
			{
				return 0.0;
			}
			return Position.TotalSeconds / Duration.TotalSeconds * 100.0;
		}
		set
		{
			if (!(Duration.TotalSeconds <= 0.0))
			{
				double value2 = Math.Clamp(value / 100.0 * Duration.TotalSeconds, 0.0, Duration.TotalSeconds);
				if (IsSeeking)
				{
					Position = TimeSpan.FromSeconds(value2);
				}
				else
				{
					_playback.Seek(TimeSpan.FromSeconds(value2));
					_winIntegration?.RefreshTimeline();
				}
			}
		}
	}

	public bool IsSeeking { get; set; }

	public string CurrentSpeedDisplay => $"{Speed:0.00}x";

	public string SpeedButtonLabel => Speed.ToString("0.##", CultureInfo.InvariantCulture) + "x";

	public bool IsSpeedPitchModified => Math.Abs(Speed - 1f) > 0.005f || Math.Abs(PitchDisplay - 1f) > 0.005f;

	private bool _linkSpeedPitch;
	private bool _isSyncingSpeedPitch;

	public bool LinkSpeedPitch
	{
		get => _linkSpeedPitch;
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_linkSpeedPitch, value))
			{
				_linkSpeedPitch = value;
				OnPropertyChanged(nameof(LinkSpeedPitch));
				if (value) ApplyLinkFromSpeed();
			}
		}
	}

	private void ApplyLinkFromSpeed()
	{
		if (_isSyncingSpeedPitch) return;
		_isSyncingSpeedPitch = true;
		try { Pitch = (float)(12.0 * Math.Log2(Math.Clamp(Speed, 0.5f, 2f))); }
		finally { _isSyncingSpeedPitch = false; }
	}

	private void ApplyLinkFromPitch()
	{
		if (_isSyncingSpeedPitch) return;
		_isSyncingSpeedPitch = true;
		try { Speed = (float)Math.Pow(2.0, Math.Clamp(Pitch / 12f, -1f, 1f)); }
		finally { _isSyncingSpeedPitch = false; }
	}

	public string CurrentPitchDisplay => $"{PitchDisplay:0.00}";

	public float SpeedLog
	{
		get
		{
			return (float)Math.Log2(Speed);
		}
		set
		{
			float speed = (float)Math.Pow(2.0, Math.Clamp(value, -1.0, 1.0));
			Speed = speed;
		}
	}

	public float PitchDisplay
	{
		get
		{
			if (Pitch == 0f)
			{
				return 1f;
			}
			return (float)Math.Pow(2.0, (double)Pitch / 12.0);
		}
		set
		{
			float num = Math.Clamp(value, 0.5f, 2f);
			float value2 = (float)(12.0 * Math.Log2(num));
			Pitch = Math.Clamp(value2, -12f, 12f);
		}
	}

	public float PitchLog
	{
		get
		{
			if (Pitch != 0f)
			{
				return (float)((double)Pitch / 12.0);
			}
			return 0f;
		}
		set
		{
			float pitch = (float)Math.Clamp((double)value * 12.0, -12.0, 12.0);
			Pitch = pitch;
		}
	}

	public string SpeedText
	{
		get
		{
			return $"{Speed:0.00}";
		}
		set
		{
			if (!_isSyncingSpeedText)
			{
				if (float.TryParse(value?.Replace("x", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
				{
					result = Math.Clamp(result, 0.5f, 2f);
					Speed = result;
				}
				OnPropertyChanged("SpeedText");
			}
		}
	}

	public string PitchText
	{
		get
		{
			return $"{PitchDisplay:0.00}";
		}
		set
		{
			if (!_isSyncingPitchText)
			{
				if (float.TryParse(value?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
				{
					result = Math.Clamp(result, 0.5f, 2f);
					float value2 = (float)(12.0 * Math.Log2(result));
					Pitch = Math.Clamp(value2, -12f, 12f);
				}
				OnPropertyChanged("PitchText");
			}
		}
	}

	public bool IsTrackListView => CurrentView == "songs";

	public string CurrentTab
	{
		get
		{
			return _currentTab;
		}
		set
		{
			if (_currentTab != value)
			{
				_currentTab = value;
				ApplyPendingLibrarySortForScope(CurrentSortScope());
				PublishFilteredForCurrentTab();
				OnPropertyChanged(nameof(EffectiveLibrarySortOrder));
				OnPropertyChanged(nameof(SortCriterionLabel));
				OnPropertyChanged(nameof(ApplicableLibrarySortCriteria));
				OnPropertyChanged("CurrentTab");
				OnPropertyChanged("IsSongsTab");
				OnPropertyChanged("IsArtistsTab");
				OnPropertyChanged("IsAlbumsTab");
				OnPropertyChanged("IsGenresTab");
				OnPropertyChanged("IsFoldersTab");
				OnPropertyChanged("HasNoMusic");
				OnPropertyChanged("IsCurrentTabLoading");
			}
		}
	}

	public bool IsSongsTab => CurrentTab == "songs";

	public bool IsArtistsTab => CurrentTab == "artists";

	public bool IsAlbumsTab => CurrentTab == "albums";

	public bool IsGenresTab => CurrentTab == "genres";

	public bool IsFoldersTab => CurrentTab == "folders";

	public int CurrentTabIndex => CurrentTab switch
	{
		"songs" => 0, 
		"artists" => 1, 
		"albums" => 2, 
		"genres" => 3, 
		"folders" => 4, 
		_ => 0, 
	};

	public bool IsSearchableView
	{
		get
		{
			switch (CurrentView)
			{
			case "songs":
			case "recent":
			case "recent_add":
			case "most_played":
			case "favorites":
			case "folder_detail":
				return true;
			default:
				return false;
			}
		}
	}

	public bool IsNonTrackListSearchableView => IsSearchableView && !IsTrackListView;

	public bool CanNavigateBack
	{
		get
		{
			if (string.Equals(CurrentView, "home", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(CurrentView))
			{
				return false;
			}
			return true;
		}
	}

	public string CurrentTrackListTitle => CurrentView switch
	{
		"recent" => "Recent Play", 
		"recent_add" => "Recent Add", 
		"most_played" => "Most Play", 
		"favorites" => "Favorites", 
		"folder_detail" => CurrentFolderName, 
		_ => "All Songs", 
	};

	public string CurrentPageTitle => CurrentView switch
	{
		"home" => "Home",
		"songs" => "All Songs",
		"artists" => "Artists",
		"albums" => "Albums",
		"genres" => "Genres",
		"playlists" => "Playlists",
		"folders" => "Folders",
		"recent" => "Recent Play",
		"recent_add" => "Recent Add",
		"most_played" => "Most Play",
		"favorites" => "Favorites",
		"artist_detail" => !string.IsNullOrEmpty(CurrentArtistName) ? $"Artists  ›  {CurrentArtistName}" : "Artist Details",
		"album_detail" => !string.IsNullOrEmpty(CurrentAlbumName) ? $"Albums  ›  {CurrentAlbumName}" : "Album Details",
		"playlist_detail" => !string.IsNullOrEmpty(CurrentPlaylistName) ? $"Playlists  ›  {CurrentPlaylistName}" : (!string.IsNullOrEmpty(CurrentPlaylist?.Name) ? $"Playlists  ›  {CurrentPlaylist.Name}" : "Playlist Details"),
		"folder_detail" => !string.IsNullOrEmpty(CurrentFolderName) ? $"Folders  ›  {CurrentFolderName}" : "Folder Details",
		"genre_detail" => !string.IsNullOrEmpty(CurrentGenreName) ? $"Genres  ›  {CurrentGenreName}" : "Genre Details",
		"queue" => "Queue",
		"settings" => "Settings",
		"theme_gallery" => "Themes & Wallpaper",
		"equalizer" => "Equalizer",
		"sleep_timer" => "Sleep Timer",
		"batch_edit" => "Batch Edit",
		"tag_editor" => "Tag Editor",
		"lrc_editor" => "Lyrics Editor",
		_ => "Music Player"
	};

	public ObservableCollection<MusicTrack> DisplayedTracks
	{
		get
		{
			// An open search box with an empty query must show the full list,
			// not an empty SearchResults collection.
			if (IsSearchActive)
			{
				return SearchResults;
			}
			return CurrentView switch
			{
				"recent" => RecentPlayTracks, 
				"recent_add" => RecentAddTracks, 
				"most_played" => MostPlayedTracks, 
				"favorites" => FavoriteTracks, 
				"folder_detail" => FolderDetailTracks, 
				_ => Tracks, 
			};
		}
	}

	public ObservableCollection<MusicTrack> DisplayedRecentPlayTracks => (IsSearchActive && CurrentView == "recent") ? SearchResults : RecentPlayTracks;
	public ObservableCollection<MusicTrack> DisplayedRecentAddTracks => (IsSearchActive && CurrentView == "recent_add") ? SearchResults : RecentAddTracks;
	public ObservableCollection<MusicTrack> DisplayedMostPlayedTracks => (IsSearchActive && CurrentView == "most_played") ? SearchResults : MostPlayedTracks;
	public ObservableCollection<MusicTrack> DisplayedFavoriteTracks => (IsSearchActive && CurrentView == "favorites") ? SearchResults : FavoriteTracks;
	public ObservableCollection<MusicTrack> DisplayedFolderDetailTracks => (IsSearchActive && CurrentView == "folder_detail") ? SearchResults : FolderDetailTracks;

	private void NotifyDedicatedDisplayedTracks(string? view)
	{
		switch (view)
		{
			case "recent":
				OnPropertyChanged(nameof(DisplayedRecentPlayTracks));
				break;
			case "recent_add":
				OnPropertyChanged(nameof(DisplayedRecentAddTracks));
				break;
			case "most_played":
				OnPropertyChanged(nameof(DisplayedMostPlayedTracks));
				break;
			case "favorites":
				OnPropertyChanged(nameof(DisplayedFavoriteTracks));
				break;
			case "folder_detail":
				OnPropertyChanged(nameof(DisplayedFolderDetailTracks));
				break;
		}
	}

	private void NotifyAllDedicatedDisplayedTracks()
	{
		OnPropertyChanged(nameof(DisplayedRecentPlayTracks));
		OnPropertyChanged(nameof(DisplayedRecentAddTracks));
		OnPropertyChanged(nameof(DisplayedMostPlayedTracks));
		OnPropertyChanged(nameof(DisplayedFavoriteTracks));
		OnPropertyChanged(nameof(DisplayedFolderDetailTracks));
	}

	public bool HasNoSearchResults
	{
		get
		{
			bool flag = IsSearching && !string.IsNullOrWhiteSpace(SearchQuery);
			if (flag)
			{
				flag = CurrentView == "folder_detail"
					? FolderDetailUnifiedRows.Count == 0
					: SelectedLibraryTab switch
					{
						"artists" => FilteredArtists.Count == 0,
						"albums" => FilteredAlbums.Count == 0,
						"genres" => FilteredGenres.Count == 0,
						_ => SearchResults.Count == 0,
					};
			}
			return flag;
		}
	}

	private string CurrentContentKey =>
		CurrentView == "songs" ? "tab:" + _currentTab : "view:" + CurrentView;

	private TabLoadingStateTracker.State GetTabLoadState(string key)
	{
		return _tabLoading.IsLoading(key) ? TabLoadingStateTracker.State.Loading : TabLoadingStateTracker.State.Loaded;
	}

	private void SetTabLoadState(string key, TabLoadingStateTracker.State state)
	{
		if (string.IsNullOrWhiteSpace(key)) return;
		if (state == TabLoadingStateTracker.State.Loading)
			_tabLoading.Begin(key);
		else
			_tabLoading.MarkLoaded(key);
		OnPropertyChanged("HasNoMusic");
		if (key == CurrentContentKey)
			OnPropertyChanged("IsCurrentTabLoading");
	}

	private int BeginTabLoad(string key)
	{
		if (string.IsNullOrWhiteSpace(key)) return 0;
		int generation = _tabLoading.Begin(key);
		OnPropertyChanged("HasNoMusic");
		if (key == CurrentContentKey)
			OnPropertyChanged("IsCurrentTabLoading");
		return generation;
	}

	private void EndTabLoad(string key, int generation)
	{
		if (string.IsNullOrWhiteSpace(key)) return;
		if (!_tabLoading.End(key, generation)) return;
		OnPropertyChanged("HasNoMusic");
		if (key == CurrentContentKey)
			OnPropertyChanged("IsCurrentTabLoading");
	}

	// True while the data for the currently displayed tab/view has not finished
	// loading. XAML may bind to this to keep Empty State hidden during loads.
	public bool IsCurrentTabLoading => _tabLoading.IsLoading(CurrentContentKey);

	public bool HasNoMusic
	{
		get
		{
			if (IsSearching) return false;
			// Never report "empty" while the current content is still loading.
			if (_tabLoading.IsLoading(CurrentContentKey)) return false;
			if (CurrentView == "songs")
			{
				return _currentTab switch
				{
					"artists" => Artists.Count == 0,
					"albums" => Albums.Count == 0,
					"genres" => Genres.Count == 0,
					"folders" => Folders.Count == 0,
					_ => DisplayedTracks.Count == 0
				};
			}
			return CurrentView switch
			{
				"recent" => RecentPlayTracks.Count == 0,
				"recent_add" => RecentAddTracks.Count == 0,
				"most_played" => MostPlayedTracks.Count == 0,
				"favorites" => FavoriteTracks.Count == 0,
				"folders" => Folders.Count == 0,
				"folder_detail" => FolderDetailTracks.Count == 0 && FolderDetailSubfolders.Count == 0,
				_ => DisplayedTracks.Count == 0
			};
		}
	}

	public BulkObservableCollection<HiddenFolder> HiddenFoldersList { get; } = new BulkObservableCollection<HiddenFolder>();

	public BulkObservableCollection<MusicTrack> HiddenTracks { get; } = new BulkObservableCollection<MusicTrack>();

	public BulkObservableCollection<string> ScanFolderList { get; } = new BulkObservableCollection<string>();


	public BulkObservableCollection<MusicTrack> DuplicateTracks { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> DeletedTracks { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<MusicTrack> MusicSelectList { get; } = new BulkObservableCollection<MusicTrack>();


	public BulkObservableCollection<PlaylistViewModel> PlaylistSelectList { get; } = new BulkObservableCollection<PlaylistViewModel>();

	private string _reverseConcealedAlbumKey = string.Empty;

	// Canonical "Album\u001fArtist" key of the album whose card artwork is
	// deterministically concealed during a reverse hero flight ("" = none).
	// Bound by album card templates so the destination cover is born at
	// Opacity=0 on frame 0 - no visual-tree search can race the render pass.
	public string ReverseConcealedAlbumKey
	{
		get => _reverseConcealedAlbumKey;
		set
		{
			if (_reverseConcealedAlbumKey != value)
			{
				_reverseConcealedAlbumKey = value;
				OnPropertyChanged(nameof(ReverseConcealedAlbumKey));
			}
		}
	}


	public BulkObservableCollection<string> LrcLocalFiles { get; } = new BulkObservableCollection<string>();


	public BulkObservableCollection<string> LrcFilteredFiles { get; } = new BulkObservableCollection<string>();





	public ObservableCollection<string> LrcSearchResults { get; } = new ObservableCollection<string>();


	public ObservableCollection<string> ThemePresets { get; } = new ObservableCollection<string> { "Dark", "Light", "Midnight Blue", "Forest", "Sunset", "Custom" };
	public BulkObservableCollection<WallpaperItem> Wallpapers { get; } = new BulkObservableCollection<WallpaperItem>();
	public BulkObservableCollection<string> WallpaperCategories { get; } = new BulkObservableCollection<string> { "All" };
	public string SelectedWallpaperCategory
	{
		get => _selectedWallpaperCategory;
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_selectedWallpaperCategory, value))
			{
				OnPropertyChanging("SelectedWallpaperCategory");
				_selectedWallpaperCategory = value;
				OnPropertyChanged("SelectedWallpaperCategory");
				FilterWallpapers();
			}
		}
	}
	public string BackgroundImagePath
	{
		get => _backgroundImagePath;
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_backgroundImagePath, value))
			{
				OnPropertyChanging("BackgroundImagePath");
				_backgroundImagePath = value;
				OnPropertyChanged("BackgroundImagePath");
			}
		}
	}

	public double WallpaperBlur
	{
		get => _wallpaperBlur;
		set
		{
			if (Math.Abs(_wallpaperBlur - value) > 0.01)
			{
				OnPropertyChanging(nameof(WallpaperBlur));
				_wallpaperBlur = value;
				OnPropertyChanged(nameof(WallpaperBlur));
			}
		}
	}

	public double WallpaperAlpha
	{
		get => _wallpaperAlpha;
		set
		{
			if (Math.Abs(_wallpaperAlpha - value) > 0.01)
			{
				OnPropertyChanging(nameof(WallpaperAlpha));
				_wallpaperAlpha = value;
				OnPropertyChanged(nameof(WallpaperAlpha));
				OnPropertyChanged(nameof(WallpaperAlphaOpacity));
			}
		}
	}

	public double WallpaperAlphaOpacity => Math.Clamp(_wallpaperAlpha / 255.0, 0.0, 1.0);

	public string ThemeEditWallpaperPath
	{
		get => _themeEditWallpaperPath;
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_themeEditWallpaperPath, value))
			{
				OnPropertyChanging(nameof(ThemeEditWallpaperPath));
				_themeEditWallpaperPath = value;
				OnPropertyChanged(nameof(ThemeEditWallpaperPath));
				RebakeThemePreview();
			}
		}
	}

	public double ThemeEditBlur
	{
		get => _themeEditBlur;
		set
		{
			if (Math.Abs(_themeEditBlur - value) > 0.01)
			{
				OnPropertyChanging(nameof(ThemeEditBlur));
				_themeEditBlur = value;
				// Coalesce preview notifications while dragging: the editor preview
				// re-blurs per tick. The getter stays live (slider thumb + save both
				// read the field), only the broadcast is throttled to ~8Hz.
				if (_themeEditBlurTimer == null)
				{
					_themeEditBlurTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
					_themeEditBlurTimer.Tick += (_, _) =>
					{
						_themeEditBlurTimer?.Stop();
						PublishThemeEditBlur();
					};
					PublishThemeEditBlur();
					_themeEditBlurTimer.Start();
				}
				else if (!_themeEditBlurTimer.IsEnabled)
				{
					PublishThemeEditBlur();
					_themeEditBlurTimer.Start();
				}
			}
		}
	}

	private void PublishThemeEditBlur()
	{
		OnPropertyChanged(nameof(ThemeEditBlur));
		RebakeThemePreview();
	}

	private System.Windows.UIElement? _themePreviewImage;
	private long _previewGen;
	public bool IsThemeCommitting { get; private set; }
	public event EventHandler? WallpaperSettingsCommitted;
	private System.Threading.CancellationTokenSource? _previewCts;
	private readonly object _previewLock = new();
	private (string path, double blur, long gen, System.Threading.CancellationToken token)? _pendingPreview;
	private System.Threading.Thread? _previewWorker;
	private readonly System.Threading.AutoResetEvent _previewSignal = new(false);
	public System.Windows.UIElement? ThemePreviewImage
	{
		get => _themePreviewImage;
		private set
		{
			if (!ReferenceEquals(_themePreviewImage, value))
			{
				_themePreviewImage = value;
				OnPropertyChanged(nameof(ThemePreviewImage));
			}
		}
	}

	// Rebakes the editor preview at half resolution (~336x189, upscaled on
	// display): ~4x cheaper per refresh than re-rendering the live 672px blur
	// effect, visually identical for a blurred preview. Runs on the throttled
	// ticks (and path changes), never per-frame. Any failure keeps the previous
	// frame — never blanks the preview.
	private void RebakeThemePreview()
	{
		try
		{
			string? path = ThemeEditWallpaperPath;
			if (string.IsNullOrWhiteSpace(path)) { ThemePreviewImage = null; return; }

			long gen = ++_previewGen;
			var oldCts = _previewCts;
			var cts = new System.Threading.CancellationTokenSource();
			_previewCts = cts;
			try { oldCts?.Cancel(); } catch { }

			lock (_previewLock)
			{
				_pendingPreview = (path, _themeEditBlur, gen, cts.Token);
			}
			EnsurePreviewWorker();
			_previewSignal.Set();
		}
		catch { }
	}

	private void EnsurePreviewWorker()
	{
		if (_previewWorker != null && _previewWorker.IsAlive) return;
		_previewWorker = new System.Threading.Thread(PreviewWorkerLoop) { IsBackground = true };
		_previewWorker.SetApartmentState(System.Threading.ApartmentState.STA);
		_previewWorker.Start();
	}

	private void PreviewWorkerLoop()
	{
		while (true)
		{
			_previewSignal.WaitOne();
			while (true)
			{
				(string path, double blur, long gen, System.Threading.CancellationToken token) req;
				lock (_previewLock)
				{
					if (_pendingPreview == null) break;
					req = _pendingPreview.Value;
					_pendingPreview = null;
				}

				if (req.token.IsCancellationRequested) continue;
				if (req.gen != _previewGen) continue;

				try
				{
					var thumb = Converters.WallpaperThumbnailConverter.GetThumbnail(req.path, 700);
					if (thumb == null) continue;
					if (req.token.IsCancellationRequested) continue;
					if (req.gen != _previewGen) continue;

					if (req.blur < 0.5)
					{
						var capturedThumb = thumb;
						if (req.gen == _previewGen && !req.token.IsCancellationRequested)
						{
							Dispatch(delegate
							{
								if (req.gen != _previewGen || req.token.IsCancellationRequested) return;
								var sharp = new System.Windows.Controls.Image { Source = capturedThumb, Stretch = System.Windows.Media.Stretch.UniformToFill, Width = 672, Height = 378 };
								ThemePreviewImage = sharp;
							});
						}
						continue;
					}

					const int w = 336, h = 189;
					double previewRadius = req.blur * 0.5;
					string cacheKey = req.path + "|700|" + req.blur.ToString("0.###") + "|" + w + "x" + h + "|v" + WallpaperBlurEngine.AlgorithmVersion;
					System.Windows.Media.Imaging.BitmapSource? result = null;
					try
					{
						lock (BlurResultCache.GetLock(cacheKey))
						{
							if (BlurResultCache.TryGet(cacheKey, out var c) && c != null)
								result = c;
							else
							{
								result = WallpaperBlurEngine.RenderAndBlur((System.Windows.Media.Imaging.BitmapSource)thumb, w, h, 96, 96, previewRadius, req.token);
								if (result != null) BlurResultCache.Store(cacheKey, result);
							}
						}
					}
					catch (OperationCanceledException) { result = null; }
					catch (Exception ex) { Utilities.LogHelper.LogError("[PreviewWorker] blur failed", ex); result = null; }
					finally { BlurResultCache.ReleaseLock(cacheKey); }

					if (result == null) continue;
					if (req.token.IsCancellationRequested) continue;
					if (req.gen != _previewGen) continue;
					if (!string.Equals(ThemeEditWallpaperPath, req.path, StringComparison.OrdinalIgnoreCase)) continue;

					var capturedResult = result;
					Dispatch(delegate
					{
						if (req.gen != _previewGen || req.token.IsCancellationRequested) return;
						var previewImage = new System.Windows.Controls.Image { Source = capturedResult, Stretch = System.Windows.Media.Stretch.UniformToFill, Width = 672, Height = 378 };
						ThemePreviewImage = previewImage;
					});
				}
				catch (OperationCanceledException) { }
				catch (Exception ex) { Utilities.LogHelper.LogError("[PreviewWorker] loop iteration failed", ex); }
			}
		}
	}

	public double ThemeEditAlpha
	{
		get => _themeEditAlpha;
		set
		{
			if (Math.Abs(_themeEditAlpha - value) > 0.01)
			{
				OnPropertyChanging(nameof(ThemeEditAlpha));
				_themeEditAlpha = value;
				OnPropertyChanged(nameof(ThemeEditAlpha));
				OnPropertyChanged(nameof(ThemeEditAlphaOpacity));
			}
		}
	}

	public double ThemeEditAlphaOpacity => Math.Clamp(_themeEditAlpha / 255.0, 0.0, 1.0);

	private RelayCommand? _chooseThemePictureCommand;
	public IRelayCommand ChooseThemePictureCommand => _chooseThemePictureCommand ??= new RelayCommand(ChooseThemePicture);

	private RelayCommand? _resetThemeEditCommand;
	public IRelayCommand ResetThemeEditCommand => _resetThemeEditCommand ??= new RelayCommand(ResetThemeEdit);

	private RelayCommand? _saveThemeEditCommand;
	public IRelayCommand SaveThemeEditCommand => _saveThemeEditCommand ??= new RelayCommand(() => _ = SaveThemeEditAsync());

	private RelayCommand? _cancelThemeEditCommand;
	public IRelayCommand CancelThemeEditCommand => _cancelThemeEditCommand ??= new RelayCommand(CancelThemeEdit);

	public BulkObservableCollection<WallpaperItem> FilteredWallpapers { get; } = new BulkObservableCollection<WallpaperItem>();


	public List<(int Id, string Name)> OutputDevices => AudioEngine.GetOutputDevices();

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string CurrentView
	{
		get
		{
			return _currentView;
		}
		[MemberNotNull("_currentView")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_currentView, value))
			{
				long tPre = Stopwatch.GetTimestamp();
				double freq = Stopwatch.Frequency;
				string oldView = _currentView;
				OnPropertyChanging("CurrentView");
				_currentView = value;
				OnCurrentViewChanged(oldView, value);
				long tMid = Stopwatch.GetTimestamp();
				OnPropertyChanged("CurrentView");
				long tPost = Stopwatch.GetTimestamp();
				if (MusicPlayer.Diagnostics.NavigationProbe.Enabled)
				{
					LogHelper.LogInfo($"[NAV-DETAIL] CurrentView='{value}' viewChangedMs={(tMid - tPre) * 1000.0 / freq:0.00} propChangedMs={(tPost - tMid) * 1000.0 / freq:0.00} totalMs={(tPost - tPre) * 1000.0 / freq:0.00}");
				}
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool IsDrawerOpen
	{
		get
		{
			return _isDrawerOpen;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_isDrawerOpen, value))
			{
				OnPropertyChanging("IsDrawerOpen");
				_isDrawerOpen = value;
				OnPropertyChanged("IsDrawerOpen");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShowMiniPlayer
	{
		get
		{
			return _showMiniPlayer;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showMiniPlayer, value))
			{
				OnPropertyChanging("ShowMiniPlayer");
				_showMiniPlayer = value;
				OnPropertyChanged("ShowMiniPlayer");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShowFullPlayer
	{
		get
		{
			return _showFullPlayer;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showFullPlayer, value))
			{
				OnPropertyChanging("ShowFullPlayer");
				_showFullPlayer = value;
				OnPropertyChanged("ShowFullPlayer");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShowEqualizer
	{
		get
		{
			return _showEqualizer;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showEqualizer, value))
			{
				OnPropertyChanging("ShowEqualizer");
				_showEqualizer = value;
				OnPropertyChanged("ShowEqualizer");
			}
		}
	}

	public bool ShowPlaylistsOverlay
	{
		get
		{
			return _showPlaylistsOverlay;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showPlaylistsOverlay, value))
			{
				OnPropertyChanging("ShowPlaylistsOverlay");
				_showPlaylistsOverlay = value;
				OnPropertyChanged("ShowPlaylistsOverlay");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShowSoundEffects
	{
		get
		{
			return _showSoundEffects;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showSoundEffects, value))
			{
				OnPropertyChanging("ShowSoundEffects");
				_showSoundEffects = value;
				OnPropertyChanged("ShowSoundEffects");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShowLyrics
	{
		get
		{
			return _showLyrics;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showLyrics, value))
			{
				OnPropertyChanging("ShowLyrics");
				_showLyrics = value;
				OnPropertyChanged("ShowLyrics");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShowSettings
	{
		get
		{
			return _showSettings;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showSettings, value))
			{
				OnPropertyChanging("ShowSettings");
				_showSettings = value;
				OnPropertyChanged("ShowSettings");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShowQueue
	{
		get
		{
			return _showQueue;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showQueue, value))
			{
				OnPropertyChanging("ShowQueue");
				_showQueue = value;
				OnPropertyChanged("ShowQueue");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShowPlaylistDetail
	{
		get
		{
			return _showPlaylistDetail;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showPlaylistDetail, value))
			{
				OnPropertyChanging("ShowPlaylistDetail");
				_showPlaylistDetail = value;
				OnPropertyChanged("ShowPlaylistDetail");
			}
		}
	}

	public bool ShowNewPlaylistOverlay
	{
		get => _showNewPlaylistOverlay;
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showNewPlaylistOverlay, value))
			{
				OnPropertyChanging("ShowNewPlaylistOverlay");
				_showNewPlaylistOverlay = value;
				OnPropertyChanged("ShowNewPlaylistOverlay");
			}
		}
	}

	public string NewPlaylistName
	{
		get => _newPlaylistName;
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_newPlaylistName, value))
			{
				OnPropertyChanging("NewPlaylistName");
				_newPlaylistName = value;
				OnPropertyChanged("NewPlaylistName");
			}
		}
	}

	public bool ShowRenamePlaylistOverlay
	{
		get => _showRenamePlaylistOverlay;
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showRenamePlaylistOverlay, value))
			{
				OnPropertyChanging("ShowRenamePlaylistOverlay");
				_showRenamePlaylistOverlay = value;
				OnPropertyChanged("ShowRenamePlaylistOverlay");
			}
		}
	}

	public string RenamePlaylistName
	{
		get => _renamePlaylistName;
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_renamePlaylistName, value))
			{
				OnPropertyChanging("RenamePlaylistName");
				_renamePlaylistName = value;
				OnPropertyChanged("RenamePlaylistName");
			}
		}
	}

	public PlaylistViewModel? RenamingPlaylist
	{
		get => _renamingPlaylist;
		set
		{
			if (!EqualityComparer<PlaylistViewModel?>.Default.Equals(_renamingPlaylist, value))
			{
				OnPropertyChanging("RenamingPlaylist");
				_renamingPlaylist = value;
				OnPropertyChanged("RenamingPlaylist");
			}
		}
	}

	public string StatusBarMessage
	{
		get => _statusBarMessage;
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_statusBarMessage, value))
			{
				OnPropertyChanging("StatusBarMessage");
				_statusBarMessage = value;
				OnPropertyChanged("StatusBarMessage");
			}
		}
	}

	public bool IsStatusBarVisible
	{
		get => _isStatusBarVisible;
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_isStatusBarVisible, value))
			{
				OnPropertyChanging("IsStatusBarVisible");
				_isStatusBarVisible = value;
				OnPropertyChanged("IsStatusBarVisible");
			}
		}
	}

	public bool IsStatusBarLoading
	{
		get => _isStatusBarLoading;
		set
		{
			if (_isStatusBarLoading == value) return;
			_isStatusBarLoading = value;
			OnPropertyChanged(nameof(IsStatusBarLoading));
		}
	}

	public void ShowStatusBarLoading(string message)
	{
		if (_loadingToast is not null && Toasts.Contains(_loadingToast))
		{
			if (_loadingToast.IsDismissing) CancelDismissCore(_loadingToast);
			_loadingToast.Message = message;
			_loadingToast.ActionText = string.Empty;
			_loadingToast.IsLoading = true;
		}
		else
		{
			_loadingToast = new ToastItem { Message = message, IsLoading = true };
			Toasts.Insert(0, _loadingToast);
		}
		SyncLegacyStatusBar();
	}

	public void ShowStatusBar(string message, int durationMs = 2500)
		=> ShowStatusBarCore(message, durationMs, string.Empty);

	private void ShowStatusBarCore(string message, int durationMs, string actionText)
	{
		if (string.IsNullOrEmpty(message))
		{
			DismissAllToastsCore();
			return;
		}

		ToastItem item;
		if (_loadingToast is not null && Toasts.Contains(_loadingToast))
		{
			item = _loadingToast;
			_loadingToast = null;
			if (item.IsDismissing) CancelDismissCore(item);
			item.Message = message;
			item.ActionText = actionText;
			item.IsLoading = false;
		}
		else
		{
			var existing = Toasts.FirstOrDefault(t =>
				!t.IsSleepTimer && !t.IsDismissing && !t.IsLoading
				&& t.Message == message && t.ActionText == actionText);
			if (existing is not null)
			{
				RestartToastTimer(existing, durationMs);
				SyncLegacyStatusBar();
				return;
			}

			item = new ToastItem { Message = message, ActionText = actionText, IsLoading = false };
			Toasts.Insert(0, item);
			EnforceTransientToastCap();
		}

		RestartToastTimer(item, durationMs);
		SyncLegacyStatusBar();
	}

	private void RestartToastTimer(ToastItem item, int durationMs)
	{
		StopToastTimer(item);
		if (durationMs <= 0) return;

		var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(durationMs) };
		TrackTransientTimer(timer);
		timer.Tick += (_, _) =>
		{
			timer.Stop();
			lock (_transientTimerGate) { _transientTimers.Remove(timer); }
			BeginDismissCore(item);
		};
		_toastTimers[item] = timer;
		timer.Start();
	}

	private void StopToastTimer(ToastItem item)
	{
		if (!_toastTimers.TryGetValue(item, out var timer)) return;
		_toastTimers.Remove(item);
		try { timer.Stop(); }
		catch (ObjectDisposedException) { }
		lock (_transientTimerGate) { _transientTimers.Remove(timer); }
	}

	// Two-phase dismissal: mark IsDismissing and let the host play the exit
	// (inner slide-out plus outer height collapse). The item is removed
	// from the collection ONLY by CompleteDismissToast, which the host
	// calls from inside its exit Storyboard.Completed — never from a timer
	// here — so the animation can never be torn down mid-flight.
	private void BeginDismissCore(ToastItem item)
	{
		if (!Toasts.Contains(item) || item.IsDismissing) return;
		StopToastTimer(item);
		item.IsDismissing = true;
		SyncLegacyStatusBar();
	}

	private void CancelDismissCore(ToastItem item)
		=> item.IsDismissing = false;

	public void CompleteDismissToast(ToastItem? item)
	{
		if (item is null) return;
		// Always remove on the UI dispatcher, and tolerate double-completion:
		// RemoveToastCore is a no-op (returns false) if already removed.
		var dispatcher = System.Windows.Application.Current?.Dispatcher;
		if (dispatcher is not null && !dispatcher.CheckAccess())
		{
			dispatcher.BeginInvoke(new Action(() => RemoveToastCore(item)));
			return;
		}
		RemoveToastCore(item);
	}

	private void EnforceTransientToastCap()
	{
		while (Toasts.Count(t => !t.IsSleepTimer && !t.IsLoading && !t.IsDismissing) > MaxTransientToasts)
		{
			var oldest = Toasts.Last(t => !t.IsSleepTimer && !t.IsLoading && !t.IsDismissing);
			BeginDismissCore(oldest);
		}
	}

	public void DismissToast(ToastItem? item)
	{
		if (item is null) return;
		BeginDismissCore(item);
	}

	private void RemoveToastCore(ToastItem item)
	{
		StopToastTimer(item);
		if (ReferenceEquals(_loadingToast, item)) _loadingToast = null;
		if (ReferenceEquals(_sleepToast, item)) _sleepToast = null;
		if (Toasts.Remove(item)) SyncLegacyStatusBar();
	}

	private void DismissAllToastsCore()
	{
		foreach (var item in Toasts.ToList()) BeginDismissCore(item);
	}

	private void SyncSleepToastCore(string remaining)
	{
		if (string.IsNullOrEmpty(remaining))
		{
			if (_sleepToast is not null) BeginDismissCore(_sleepToast);
			return;
		}

		if (_sleepToast is not null && Toasts.Contains(_sleepToast))
		{
			if (_sleepToast.IsDismissing) CancelDismissCore(_sleepToast);
			_sleepToast.Message = $"Sleep timer · {remaining}";
		}
		else
		{
			_sleepToast = new ToastItem { IsSleepTimer = true, Message = $"Sleep timer · {remaining}" };
			Toasts.Insert(0, _sleepToast);
		}
		SyncLegacyStatusBar();
	}

	private void SyncLegacyStatusBar()
	{
		var latest = Toasts.FirstOrDefault(t => !t.IsSleepTimer);
		StatusBarMessage = latest?.Message ?? string.Empty;
		IsStatusBarLoading = _loadingToast is not null && Toasts.Contains(_loadingToast);
		IsStatusBarHiddenLinkVisible = latest?.HasAction == true;
		IsStatusBarVisible = Toasts.Any(t => !t.IsSleepTimer);
	}

	public long ThemeApplyGeneration => _themeApplyGeneration;

	public void NotifyThemeApplyCompleted(long generation, bool success)
	{
		System.Threading.Tasks.TaskCompletionSource<bool>? tcs = null;
		lock (_themeApplyTcsLock)
		{
			if (generation != _themeApplyGeneration) return;
			tcs = _themeApplyTcs;
			if (tcs == null) return;
			_themeApplyTcs = null;
		}
		if (tcs != null)
		{
			try { tcs.TrySetResult(success); }
			catch { }
		}
	}

	public bool IsStatusBarHiddenLinkVisible
	{
		get => _isStatusBarHiddenLinkVisible;
		set
		{
			if (_isStatusBarHiddenLinkVisible == value) return;
			_isStatusBarHiddenLinkVisible = value;
			OnPropertyChanged(nameof(IsStatusBarHiddenLinkVisible));
		}
	}

	public void ShowHiddenSuccessBar()
		=> ShowStatusBarCore("Hidden successfully. You can manage them in ", 4000, "Hidden files.");

	public int CurrentPlaylistId
	{
		get => _currentPlaylistId;
		set
		{
			if (!EqualityComparer<int>.Default.Equals(_currentPlaylistId, value))
			{
				OnPropertyChanging("CurrentPlaylistId");
				_currentPlaylistId = value;
				OnPropertyChanged("CurrentPlaylistId");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public Playlist? CurrentPlaylist
	{
		get
		{
			return _currentPlaylist;
		}
		set
		{
			if (!EqualityComparer<Playlist>.Default.Equals(_currentPlaylist, value))
			{
				OnPropertyChanging("CurrentPlaylist");
				_currentPlaylist = value;
				OnPropertyChanged("CurrentPlaylist");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string SearchQuery
	{
		get
		{
			return _searchQuery;
		}
		[MemberNotNull("_searchQuery")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_searchQuery, value))
			{
				OnPropertyChanging("SearchQuery");
				_searchQuery = value;
				OnSearchQueryChanged(value);
				OnPropertyChanged("SearchQuery");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool IsSearching
	{
		get
		{
			return _isSearching;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_isSearching, value))
			{
				OnPropertyChanging("IsSearching");
				_isSearching = value;
				OnIsSearchingChanged(value);
				OnPropertyChanged("IsSearching");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool IsWindowMaximized
	{
		get
		{
			return _isWindowMaximized;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_isWindowMaximized, value))
			{
				OnPropertyChanging("IsWindowMaximized");
				_isWindowMaximized = value;
				OnPropertyChanged("IsWindowMaximized");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string LibrarySortOrder
	{
		get
		{
			return _librarySortOrder;
		}
		[MemberNotNull("_librarySortOrder")]
		set
		{
			string normalized = NormalizeSortCriterion(value);
			if (!EqualityComparer<string>.Default.Equals(_librarySortOrder, normalized))
			{
				OnPropertyChanging("LibrarySortOrder");
				_librarySortOrder = normalized;
				OnPropertyChanged("LibrarySortOrder");
				OnPropertyChanged(nameof(SortCriterionLabel));
				OnPropertyChanged(nameof(EffectiveLibrarySortOrder));
				OnPropertyChanged(nameof(ApplicableLibrarySortCriteria));
			}
		}
	}

	/// <summary>The active sort criterion, shown in the sort menu header.</summary>
	public string SortCriterionLabel => SortCriterionDisplayName(EffectiveLibrarySortOrder);

	/// <summary>The direction of the active sort ("▲" ascending / "▼" descending).</summary>
	public string SortDirectionGlyph => IsLibrarySortDescending ? "▼" : "▲";

	/// <summary>
	/// The criterion that is really applied to the collection on screen. The
	/// artist / album / genre / folder cards only have a name, so criteria that
	/// do not apply to them fall back to that name - the menu shows what is
	/// actually in effect instead of a criterion that would be ignored.
	/// </summary>
	public string EffectiveLibrarySortOrder =>
		EffectiveSortCriterion(LibrarySortOrder, CurrentSortCollection());

	/// <summary>
	/// The criteria that can be applied to a collection.
	///
	/// Every tab only offers the criteria that match the information it shows:
	/// the songs list has all of them, the artist grid can be sorted by name,
	/// track count, total duration or newest year, the album grid additionally
	/// by artist and year, the genre grid by name, track count or duration and
	/// the folder list by name or track count.
	/// </summary>
	private static string SortCriteriaForCollection(LibrarySortCollection collection) => collection switch
	{
		LibrarySortCollection.Artists => "title|size|duration|year|date_added|random",
		LibrarySortCollection.Albums => "title|artist|year|size|duration|date_added|random",
		LibrarySortCollection.Genres => "title|size|duration|year|date_added|random",
		LibrarySortCollection.Folders => "title|size|duration|year|date_added|random",
		_ => "title|artist|album|year|duration|size|date_added|folder|random",
	};

	internal static string ApplicableSortCriteria(string scope) => LibrarySortHelper.ApplicableSortCriteria(scope);

	internal static LibrarySortCollection CollectionForScope(string scope) => LibrarySortHelper.CollectionForScope(scope);

	internal static bool IsSortCriterionApplicable(string scope, string criterion) =>
		LibrarySortHelper.IsSortCriterionApplicable(scope, criterion);

	/// <summary>The criteria the sort menu offers for the tab on screen.</summary>
	public string ApplicableLibrarySortCriteria => ApplicableSortCriteria(CurrentSortScope());

	private LibrarySortCollection CurrentSortCollection() => CollectionForScope(CurrentSortScope());

	internal static string SortCriterionDisplayName(string? criterion) => LibrarySortHelper.SortCriterionDisplayName(criterion);

	/// <summary>
	/// The direction of the active sort.
	///
	/// Every criterion remembers its own direction (the usual behaviour of a
	/// sortable list): "Date added" stays "newest first" while "Title" stays
	/// "A→Z", and picking a criterion again only reverses that criterion.
	/// </summary>
	public bool IsLibrarySortDescending
	{
		get
		{
			return IsDescendingFor(LibrarySortOrder);
		}
		set
		{
			string criterion = NormalizeSortCriterion(LibrarySortOrder);
			if (IsDescendingFor(criterion) == value) return;

			OnPropertyChanging("IsLibrarySortDescending");
			_sortDirections[criterion] = value;
			SaveSortDirections();
			OnPropertyChanged("IsLibrarySortDescending");
			OnPropertyChanged(nameof(SortDirectionGlyph));
		}
	}

	private readonly Dictionary<string, bool> _sortDirections = new(StringComparer.Ordinal);

	private const string SortDirectionsSettingKey = "pref_library_sort_directions";

	private bool IsDescendingFor(string criterion) =>
		ResolveDirection(_sortDirections, criterion);

	/// <summary>
	/// The direction of a criterion: its own remembered direction, or its
	/// natural one ("date added" starts with the newest first).
	/// </summary>
	internal static bool ResolveDirection(IReadOnlyDictionary<string, bool> directions, string criterion) =>
		LibrarySortHelper.ResolveDirection(directions, criterion);

	private void LoadSortDirections()
	{
		string stored = _db.GetSetting(SortDirectionsSettingKey);
		if (string.IsNullOrWhiteSpace(stored)) return;

		try
		{
			using var document = System.Text.Json.JsonDocument.Parse(stored);
			foreach (var property in document.RootElement.EnumerateObject())
			{
				if (property.Value.ValueKind == System.Text.Json.JsonValueKind.True ||
					property.Value.ValueKind == System.Text.Json.JsonValueKind.False)
				{
					_sortDirections[NormalizeSortCriterion(property.Name)] = property.Value.GetBoolean();
				}
			}
		}
		catch
		{
			// A broken setting must never stop the app: the natural direction is used.
		}
	}

	private void SaveSortDirections()
	{
		try
		{
			var payload = _sortDirections.ToDictionary(p => p.Key, p => p.Value);
			_db.SetSetting(SortDirectionsSettingKey, System.Text.Json.JsonSerializer.Serialize(payload));
		}
		catch
		{
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string SelectedLibraryTab
	{
		get
		{
			return _selectedLibraryTab;
		}
		[MemberNotNull("_selectedLibraryTab")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_selectedLibraryTab, value))
			{
				OnPropertyChanging("SelectedLibraryTab");
				_selectedLibraryTab = value;
				OnPropertyChanged("SelectedLibraryTab");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool IsSelectMode
	{
		get
		{
			return _isSelectMode;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_isSelectMode, value))
			{
				OnPropertyChanging("IsSelectMode");
				_isSelectMode = value;
				OnPropertyChanged("IsSelectMode");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool IsSongsSectionCollapsed
	{
		get
		{
			return _isSongsSectionCollapsed;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_isSongsSectionCollapsed, value))
			{
				OnPropertyChanging("IsSongsSectionCollapsed");
				_isSongsSectionCollapsed = value;
				OnPropertyChanged("IsSongsSectionCollapsed");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public MusicTrack? BottomSheetTrack
	{
		get
		{
			return _bottomSheetTrack;
		}
		set
		{
			if (!EqualityComparer<MusicTrack>.Default.Equals(_bottomSheetTrack, value))
			{
				OnPropertyChanging("BottomSheetTrack");
				_bottomSheetTrack = value;
				OnPropertyChanged("BottomSheetTrack");
			}
		}
	}

	public List<MusicTrack>? PendingTracksToAdd { get; set; }

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShowTrackInfo
	{
		get
		{
			return _showTrackInfo;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showTrackInfo, value))
			{
				OnPropertyChanging("ShowTrackInfo");
				_showTrackInfo = value;
				OnPropertyChanged("ShowTrackInfo");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShowSortMenu
	{
		get
		{
			return _showSortMenu;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showSortMenu, value))
			{
				OnPropertyChanging("ShowSortMenu");
				_showSortMenu = value;
				OnPropertyChanged("ShowSortMenu");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShowLyricsSettings
	{
		get
		{
			return _showLyricsSettings;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showLyricsSettings, value))
			{
				OnPropertyChanging("ShowLyricsSettings");
				_showLyricsSettings = value;
				OnPropertyChanged("ShowLyricsSettings");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShowLyricsSpeedPanel
	{
		get
		{
			return _showLyricsSpeedPanel;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_showLyricsSpeedPanel, value))
			{
				OnPropertyChanging("ShowLyricsSpeedPanel");
				_showLyricsSpeedPanel = value;
				OnPropertyChanged("ShowLyricsSpeedPanel");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public MusicTrack? CurrentTrack
	{
		get
		{
			return _currentTrack;
		}
		set
		{
			if (!EqualityComparer<MusicTrack>.Default.Equals(_currentTrack, value))
			{
				OnPropertyChanging("CurrentTrack");
				_currentTrack = value;
				OnCurrentTrackChanged(value);
				OnPropertyChanged("CurrentTrack");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool IsPlaying
	{
		get
		{
			return _isPlaying;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_isPlaying, value))
			{
				OnPropertyChanging("IsPlaying");
				_isPlaying = value;
				OnPropertyChanged("IsPlaying");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public TimeSpan Position
	{
		get
		{
			return _position;
		}
		set
		{
			if (!EqualityComparer<TimeSpan>.Default.Equals(_position, value))
			{
				OnPropertyChanging("Position");
				_position = value;
				OnPropertyChanged("Position");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public TimeSpan Duration
	{
		get
		{
			return _duration;
		}
		set
		{
			if (!EqualityComparer<TimeSpan>.Default.Equals(_duration, value))
			{
				OnPropertyChanging("Duration");
				_duration = value;
				OnPropertyChanged("Duration");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Volume
	{
		get
		{
			return _volume;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_volume, value))
			{
				OnPropertyChanging("Volume");
				_volume = value;
				OnVolumeChanged(value);
				OnPropertyChanged("Volume");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Balance
	{
		get
		{
			return _balance;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_balance, value))
			{
				OnPropertyChanging("Balance");
				_balance = value;
				OnBalanceChanged(value);
				OnPropertyChanged("Balance");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Speed
	{
		get
		{
			return _speed;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_speed, value))
			{
				OnPropertyChanging("Speed");
				_speed = value;
				OnSpeedChanged(value);
				OnPropertyChanged("Speed");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Pitch
	{
		get
		{
			return _pitch;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_pitch, value))
			{
				OnPropertyChanging("Pitch");
				_pitch = value;
				OnPitchChanged(value);
				OnPropertyChanged("Pitch");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool IsFavorite
	{
		get
		{
			return _isFavorite;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_isFavorite, value))
			{
				OnPropertyChanging("IsFavorite");
				_isFavorite = value;
				OnPropertyChanged("IsFavorite");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ShuffleEnabled
	{
		get
		{
			return _shuffleEnabled;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_shuffleEnabled, value))
			{
				OnPropertyChanging("ShuffleEnabled");
				_shuffleEnabled = value;
				OnPropertyChanged("ShuffleEnabled");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public PlayMode PlayMode
	{
		get
		{
			return _playMode;
		}
		set
		{
			if (!EqualityComparer<PlayMode>.Default.Equals(_playMode, value))
			{
				OnPropertyChanging("PlayMode");
				_playMode = value;
				OnPropertyChanged("PlayMode");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public CurrentlyPlayingPage CurrentlyPlayingPage
	{
		get
		{
			return _currentlyPlayingPage;
		}
		set
		{
			if (!EqualityComparer<CurrentlyPlayingPage>.Default.Equals(_currentlyPlayingPage, value))
			{
				OnPropertyChanging("CurrentlyPlayingPage");
				_currentlyPlayingPage = value;
				OnCurrentlyPlayingPageChanged(value);
				OnPropertyChanged("CurrentlyPlayingPage");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string CurrentLyricText
	{
		get
		{
			return _currentLyricText;
		}
		[MemberNotNull("_currentLyricText")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_currentLyricText, value))
			{
				OnPropertyChanging("CurrentLyricText");
				_currentLyricText = value;
				OnPropertyChanged("CurrentLyricText");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public int CurrentLyricIndex
	{
		get
		{
			return _currentLyricIndex;
		}
		set
		{
			if (!EqualityComparer<int>.Default.Equals(_currentLyricIndex, value))
			{
				OnPropertyChanging("CurrentLyricIndex");
				_currentLyricIndex = value;
				OnPropertyChanged("CurrentLyricIndex");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string LyricsSourcePath
	{
		get
		{
			return _lyricsSourcePath;
		}
		[MemberNotNull("_lyricsSourcePath")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_lyricsSourcePath, value))
			{
				OnPropertyChanging("LyricsSourcePath");
				_lyricsSourcePath = value;
				OnPropertyChanged("LyricsSourcePath");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool IsScanning
	{
		get
		{
			return _isScanning;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_isScanning, value))
			{
				OnPropertyChanging("IsScanning");
				_isScanning = value;
				OnPropertyChanged("IsScanning");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool IsInitializing
	{
		get
		{
			return _isInitializing;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_isInitializing, value))
			{
				OnPropertyChanging("IsInitializing");
				_isInitializing = value;
				OnPropertyChanged("IsInitializing");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public int ScanProgress
	{
		get
		{
			return _scanProgress;
		}
		set
		{
			if (!EqualityComparer<int>.Default.Equals(_scanProgress, value))
			{
				OnPropertyChanging("ScanProgress");
				_scanProgress = value;
				OnPropertyChanged("ScanProgress");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string ScanStatus
	{
		get
		{
			return _scanStatus;
		}
		[MemberNotNull("_scanStatus")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_scanStatus, value))
			{
				OnPropertyChanging("ScanStatus");
				_scanStatus = value;
				OnPropertyChanged("ScanStatus");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public EqPreset CurrentEqPreset
	{
		get
		{
			return _currentEqPreset;
		}
		[MemberNotNull("_currentEqPreset")]
		set
		{
			if (!EqualityComparer<EqPreset>.Default.Equals(_currentEqPreset, value))
			{
				OnPropertyChanging("CurrentEqPreset");
				_currentEqPreset = value;
				OnCurrentEqPresetChanged(value);
				OnPropertyChanged("CurrentEqPreset");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool EqEnabled
	{
		get
		{
			return _eqEnabled;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_eqEnabled, value))
			{
				OnPropertyChanging("EqEnabled");
				_eqEnabled = value;
				OnEqEnabledChanged(value);
				OnPropertyChanged("EqEnabled");
			}
		}
	}

	public float PreampDb
	{
		get
		{
			return _preampDb;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_preampDb, value))
			{
				OnPropertyChanging("PreampDb");
				_preampDb = value;
				OnPreampDbChanged(value);
				OnPropertyChanged("PreampDb");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Band0
	{
		get
		{
			return _band0;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_band0, value))
			{
				OnPropertyChanging("Band0");
				_band0 = value;
				OnBand0Changed(value);
				OnPropertyChanged("Band0");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Band1
	{
		get
		{
			return _band1;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_band1, value))
			{
				OnPropertyChanging("Band1");
				_band1 = value;
				OnBand1Changed(value);
				OnPropertyChanged("Band1");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Band2
	{
		get
		{
			return _band2;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_band2, value))
			{
				OnPropertyChanging("Band2");
				_band2 = value;
				OnBand2Changed(value);
				OnPropertyChanged("Band2");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Band3
	{
		get
		{
			return _band3;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_band3, value))
			{
				OnPropertyChanging("Band3");
				_band3 = value;
				OnBand3Changed(value);
				OnPropertyChanged("Band3");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Band4
	{
		get
		{
			return _band4;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_band4, value))
			{
				OnPropertyChanging("Band4");
				_band4 = value;
				OnBand4Changed(value);
				OnPropertyChanged("Band4");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Band5
	{
		get
		{
			return _band5;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_band5, value))
			{
				OnPropertyChanging("Band5");
				_band5 = value;
				OnBand5Changed(value);
				OnPropertyChanged("Band5");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Band6
	{
		get
		{
			return _band6;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_band6, value))
			{
				OnPropertyChanging("Band6");
				_band6 = value;
				OnBand6Changed(value);
				OnPropertyChanged("Band6");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Band7
	{
		get
		{
			return _band7;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_band7, value))
			{
				OnPropertyChanging("Band7");
				_band7 = value;
				OnBand7Changed(value);
				OnPropertyChanged("Band7");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Band8
	{
		get
		{
			return _band8;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_band8, value))
			{
				OnPropertyChanging("Band8");
				_band8 = value;
				OnBand8Changed(value);
				OnPropertyChanged("Band8");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float Band9
	{
		get
		{
			return _band9;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_band9, value))
			{
				OnPropertyChanging("Band9");
				_band9 = value;
				OnBand9Changed(value);
				OnPropertyChanged("Band9");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float BassBoostStrength
	{
		get
		{
			return _bassBoostStrength;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_bassBoostStrength, value))
			{
				OnPropertyChanging("BassBoostStrength");
				_bassBoostStrength = value;
				OnBassBoostStrengthChanged(value);
				OnPropertyChanged("BassBoostStrength");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool BassBoostEnabled
	{
		get
		{
			return _bassBoostEnabled;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_bassBoostEnabled, value))
			{
				OnPropertyChanging("BassBoostEnabled");
				_bassBoostEnabled = value;
				OnBassBoostEnabledChanged(value);
				OnPropertyChanged("BassBoostEnabled");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float VirtualizerStrength
	{
		get
		{
			return _virtualizerStrength;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_virtualizerStrength, value))
			{
				OnPropertyChanging("VirtualizerStrength");
				_virtualizerStrength = value;
				OnVirtualizerStrengthChanged(value);
				OnPropertyChanged("VirtualizerStrength");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool VirtualizerEnabled
	{
		get
		{
			return _virtualizerEnabled;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_virtualizerEnabled, value))
			{
				OnPropertyChanging("VirtualizerEnabled");
				_virtualizerEnabled = value;
				OnVirtualizerEnabledChanged(value);
				OnPropertyChanged("VirtualizerEnabled");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public ReverbPreset ReverbPreset
	{
		get
		{
			return _reverbPreset;
		}
		set
		{
			if (!EqualityComparer<ReverbPreset>.Default.Equals(_reverbPreset, value))
			{
				OnPropertyChanging("ReverbPreset");
				_reverbPreset = value;
				OnReverbPresetChanged(value);
				OnPropertyChanged("ReverbPreset");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool ReverbEnabled
	{
		get
		{
			return _reverbEnabled;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_reverbEnabled, value))
			{
				OnPropertyChanging("ReverbEnabled");
				_reverbEnabled = value;
				OnReverbEnabledChanged(value);
				OnPropertyChanged("ReverbEnabled");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool LoudnessEnabled
	{
		get
		{
			return _loudnessEnabled;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_loudnessEnabled, value))
			{
				OnPropertyChanging("LoudnessEnabled");
				_loudnessEnabled = value;
				OnLoudnessEnabledChanged(value);
				OnPropertyChanged("LoudnessEnabled");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float LoudnessGain
	{
		get
		{
			return _loudnessGain;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_loudnessGain, value))
			{
				OnPropertyChanging("LoudnessGain");
				_loudnessGain = value;
				OnLoudnessGainChanged(value);
				OnPropertyChanged("LoudnessGain");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public int CurrentSoundEffect
	{
		get
		{
			return _currentSoundEffect;
		}
		set
		{
			if (!EqualityComparer<int>.Default.Equals(_currentSoundEffect, value))
			{
				OnPropertyChanging("CurrentSoundEffect");
				_currentSoundEffect = value;
				OnCurrentSoundEffectChanged(value);
				OnPropertyChanged("CurrentSoundEffect");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public float SoundEffectIntensity
	{
		get
		{
			return _soundEffectIntensity;
		}
		set
		{
			if (!EqualityComparer<float>.Default.Equals(_soundEffectIntensity, value))
			{
				OnPropertyChanging("SoundEffectIntensity");
				_soundEffectIntensity = value;
				OnPropertyChanged("SoundEffectIntensity");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool IsMagicSoundOn
	{
		get
		{
			return _isMagicSoundOn;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_isMagicSoundOn, value))
			{
				OnPropertyChanging("IsMagicSoundOn");
				_isMagicSoundOn = value;
				OnIsMagicSoundOnChanged(value);
				OnPropertyChanged("IsMagicSoundOn");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public PlaylistViewModel? SelectedPlaylistForEdit
	{
		get
		{
			return _selectedPlaylistForEdit;
		}
		set
		{
			if (!EqualityComparer<PlaylistViewModel>.Default.Equals(_selectedPlaylistForEdit, value))
			{
				OnPropertyChanging("SelectedPlaylistForEdit");
				_selectedPlaylistForEdit = value;
				OnPropertyChanged("SelectedPlaylistForEdit");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public BulkObservableCollection<MusicTrack> PlaylistEditTracks
	{
		get
		{
			return _playlistEditTracks;
		}
		[MemberNotNull("_playlistEditTracks")]
		set
		{
			if (!EqualityComparer<BulkObservableCollection<MusicTrack>>.Default.Equals(_playlistEditTracks, value))
			{
				OnPropertyChanging("PlaylistEditTracks");
				_playlistEditTracks = value;
				OnPropertyChanged("PlaylistEditTracks");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public MusicTrack? EditingTrack
	{
		get
		{
			return _editingTrack;
		}
		set
		{
			if (!EqualityComparer<MusicTrack>.Default.Equals(_editingTrack, value))
			{
				OnPropertyChanging("EditingTrack");
				_editingTrack = value;
				OnPropertyChanged("EditingTrack");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string EditTitle
	{
		get
		{
			return _editTitle;
		}
		[MemberNotNull("_editTitle")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_editTitle, value))
			{
				OnPropertyChanging("EditTitle");
				_editTitle = value;
				OnPropertyChanged("EditTitle");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string EditArtist
	{
		get
		{
			return _editArtist;
		}
		[MemberNotNull("_editArtist")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_editArtist, value))
			{
				OnPropertyChanging("EditArtist");
				_editArtist = value;
				OnPropertyChanged("EditArtist");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string EditAlbum
	{
		get
		{
			return _editAlbum;
		}
		[MemberNotNull("_editAlbum")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_editAlbum, value))
			{
				OnPropertyChanging("EditAlbum");
				_editAlbum = value;
				OnPropertyChanged("EditAlbum");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string AlbumSearchQuery
	{
		get
		{
			return _albumSearchQuery;
		}
		[MemberNotNull("_albumSearchQuery")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_albumSearchQuery, value))
			{
				OnPropertyChanging("AlbumSearchQuery");
				_albumSearchQuery = value;
				OnPropertyChanged("AlbumSearchQuery");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string AlbumArtStatus
	{
		get
		{
			return _albumArtStatus;
		}
		[MemberNotNull("_albumArtStatus")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_albumArtStatus, value))
			{
				OnPropertyChanging("AlbumArtStatus");
				_albumArtStatus = value;
				OnPropertyChanged("AlbumArtStatus");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string LrcEditText
	{
		get
		{
			return _lrcEditText;
		}
		[MemberNotNull("_lrcEditText")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_lrcEditText, value))
			{
				OnPropertyChanging("LrcEditText");
				_lrcEditText = value;
				OnPropertyChanged("LrcEditText");
			}
		}
	}

	/// <summary>.lrc path shown as the editor subtitle (derived from the audio path).</summary>
	public string LrcEditPath => _lrcEditPath;

	// Edit Lyrics is an overlay INSIDE the FullPlayer, not a route change,
	// so opening it never hides the player behind it.
	private bool _showLrcEditOverlay;
	public bool ShowLrcEditOverlay
	{
		get => _showLrcEditOverlay;
		set
		{
			if (_showLrcEditOverlay == value) return;
			_showLrcEditOverlay = value;
			OnPropertyChanged("ShowLrcEditOverlay");
		}
	}

	private RelayCommand? cancelLrcEditCommand;
	public IRelayCommand CancelLrcEditCommand => cancelLrcEditCommand ?? (cancelLrcEditCommand = new RelayCommand(CancelLrcEdit));

	private void CancelLrcEdit()
	{
		ShowLrcEditOverlay = false;
		CleanupLrcEditIfEmpty();
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool LrcEditShowValidation
	{
		get
		{
			return _lrcEditShowValidation;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_lrcEditShowValidation, value))
			{
				OnPropertyChanging("LrcEditShowValidation");
				_lrcEditShowValidation = value;
				OnPropertyChanged("LrcEditShowValidation");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public string SelectedTheme
	{
		get
		{
			return _selectedTheme;
		}
		[MemberNotNull("_selectedTheme")]
		set
		{
			if (!EqualityComparer<string>.Default.Equals(_selectedTheme, value))
			{
				OnPropertyChanging("SelectedTheme");
				_selectedTheme = value;
				OnPropertyChanged("SelectedTheme");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public bool IsStatusBarLyricsEnabled
	{
		get
		{
			return _isStatusBarLyricsEnabled;
		}
		set
		{
			if (!EqualityComparer<bool>.Default.Equals(_isStatusBarLyricsEnabled, value))
			{
				OnPropertyChanging("IsStatusBarLyricsEnabled");
				_isStatusBarLyricsEnabled = value;
				OnPropertyChanged("IsStatusBarLyricsEnabled");
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<object?> SetPlayingPageCommand => setPlayingPageCommand ?? (setPlayingPageCommand = new RelayCommand<object>(SetPlayingPage));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ToggleDrawerCommand => toggleDrawerCommand ?? (toggleDrawerCommand = new RelayCommand(ToggleDrawer));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand CloseDrawerCommand => closeDrawerCommand ?? (closeDrawerCommand = new RelayCommand(CloseDrawer));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenFullPlayerCommand => openFullPlayerCommand ?? (openFullPlayerCommand = new RelayCommand(OpenFullPlayer));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand CloseFullPlayerCommand => closeFullPlayerCommand ?? (closeFullPlayerCommand = new RelayCommand(CloseFullPlayer));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand GoBackCommand => goBackCommand ?? (goBackCommand = new RelayCommand(GoBack));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand PlayPauseCommand => playPauseCommand ?? (playPauseCommand = new RelayCommand(PlayPause));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand StopCommand => stopCommand ?? (stopCommand = new RelayCommand(Stop));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand NextCommand => nextCommand ?? (nextCommand = new RelayCommand(Next));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand PreviousCommand => previousCommand ?? (previousCommand = new RelayCommand(Previous));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<object?> PlayFileCommand => playFileCommand ?? (playFileCommand = new RelayCommand<object>(PlayFile));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<object?> PlayFilesCommand => playFilesCommand ?? (playFilesCommand = new RelayCommand<object>(PlayFiles));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<object?> SeekRelativeCommand => seekRelativeCommand ?? (seekRelativeCommand = new RelayCommand<object>(SeekRelative));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string> SetSpeedPresetCommand => setSpeedPresetCommand ?? (setSpeedPresetCommand = new RelayCommand<string>(SetSpeedPreset));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ResetSpeedPitchCommand => resetSpeedPitchCommand ?? (resetSpeedPitchCommand = new RelayCommand(ResetSpeedPitch));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<object?> ToggleSoundEffectCommand => toggleSoundEffectCommand ?? (toggleSoundEffectCommand = new RelayCommand<object>(ToggleSoundEffect));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<EqPreset?> SelectEqPresetCommand => selectEqPresetCommand ?? (selectEqPresetCommand = new RelayCommand<EqPreset>(SelectEqPreset));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ToggleShuffleCommand => toggleShuffleCommand ?? (toggleShuffleCommand = new RelayCommand(ToggleShuffle));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ToggleRepeatCommand => toggleRepeatCommand ?? (toggleRepeatCommand = new RelayCommand(ToggleRepeat));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ToggleFavoriteCommand => toggleFavoriteCommand ?? (toggleFavoriteCommand = new RelayCommand(ToggleFavorite));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IAsyncRelayCommand ShuffleAllCommand => shuffleAllCommand ?? (shuffleAllCommand = new AsyncRelayCommand(ShuffleAllAsync));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ToggleSelectModeCommand => toggleSelectModeCommand ?? (toggleSelectModeCommand = new RelayCommand(ToggleSelectMode));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> PlayTrackCommand => playTrackCommand ?? (playTrackCommand = new RelayCommand<MusicTrack>(PlayTrack));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<HomeCard?> HomeCardClickCommand => homeCardClickCommand ?? (homeCardClickCommand = new RelayCommand<HomeCard>(OnHomeCardClick));

	private string _selectedSettingsSection = "All";
	public string SelectedSettingsSection
	{
		get => _selectedSettingsSection;
		set
		{
			if (!string.Equals(_selectedSettingsSection, value, StringComparison.Ordinal))
			{
				_selectedSettingsSection = string.IsNullOrEmpty(value) ? "All" : value;
				OnPropertyChanged(nameof(SelectedSettingsSection));
			}
		}
	}

	private string _settingsSearchText = string.Empty;
	public string SettingsSearchText
	{
		get => _settingsSearchText;
		set
		{
			if (!string.Equals(_settingsSearchText, value, StringComparison.Ordinal))
			{
				_settingsSearchText = value ?? string.Empty;
				OnPropertyChanged(nameof(SettingsSearchText));
			}
		}
	}

	private RelayCommand<string>? selectSettingsSectionCommand;
	public IRelayCommand<string?> SelectSettingsSectionCommand => selectSettingsSectionCommand ?? (selectSettingsSectionCommand = new RelayCommand<string>(s => { if (!string.IsNullOrEmpty(s)) SelectedSettingsSection = s; }));

	public string AppVersion => System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? string.Empty;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string> NavigateCommand => navigateCommand ?? (navigateCommand = new RelayCommand<string>(Navigate));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ShowEqualizerPanelCommand => showEqualizerPanelCommand ?? (showEqualizerPanelCommand = new RelayCommand(ShowEqualizerPanel));

	public IRelayCommand ResetEqualizerCommand => resetEqualizerCommand ?? (resetEqualizerCommand = new RelayCommand(ResetEqualizer));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ShowSoundEffectsPanelCommand => showSoundEffectsPanelCommand ?? (showSoundEffectsPanelCommand = new RelayCommand(ShowSoundEffectsPanel));


	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ShowLyricsPanelCommand => showLyricsPanelCommand ?? (showLyricsPanelCommand = new RelayCommand(ShowLyricsPanel));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ShowSettingsPanelCommand => showSettingsPanelCommand ?? (showSettingsPanelCommand = new RelayCommand(ShowSettingsPanel));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ShowQueuePanelCommand => showQueuePanelCommand ?? (showQueuePanelCommand = new RelayCommand(ShowQueuePanel));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string> SwitchArtistDetailTabCommand => switchArtistDetailTabCommand ?? (switchArtistDetailTabCommand = new RelayCommand<string>(SwitchArtistDetailTab));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand PlayArtistCommand => playArtistCommand ?? (playArtistCommand = new RelayCommand(PlayArtist));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ShuffleArtistCommand => shuffleArtistCommand ?? (shuffleArtistCommand = new RelayCommand(ShuffleArtist));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand AddArtistToQueueCommand => addArtistToQueueCommand ?? (addArtistToQueueCommand = new RelayCommand(AddArtistToQueue));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand PlayAlbumCommand => playAlbumCommand ?? (playAlbumCommand = new RelayCommand(PlayAlbum));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ShuffleAlbumCommand => shuffleAlbumCommand ?? (shuffleAlbumCommand = new RelayCommand(ShuffleAlbum));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand AddAlbumToQueueCommand => addAlbumToQueueCommand ?? (addAlbumToQueueCommand = new RelayCommand(AddAlbumToQueue));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand PlayPlaylistDetailCommand => playPlaylistDetailCommand ?? (playPlaylistDetailCommand = new RelayCommand(PlayPlaylistDetail));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ShufflePlaylistDetailCommand => shufflePlaylistDetailCommand ?? (shufflePlaylistDetailCommand = new RelayCommand(ShufflePlaylistDetail));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand PlayGenreDetailCommand => playGenreDetailCommand ?? (playGenreDetailCommand = new RelayCommand(PlayGenreDetail));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ShuffleGenreDetailCommand => shuffleGenreDetailCommand ?? (shuffleGenreDetailCommand = new RelayCommand(ShuffleGenreDetail));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand AddPlaylistDetailToQueueCommand => addPlaylistDetailToQueueCommand ?? (addPlaylistDetailToQueueCommand = new RelayCommand(AddPlaylistDetailToQueue));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> RemoveTrackFromPlaylistCommand => removeTrackFromPlaylistCommand ?? (removeTrackFromPlaylistCommand = new RelayCommand<MusicTrack>(RemoveTrackFromPlaylist));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IAsyncRelayCommand AddManagedFolderCommand => addManagedFolderCommand ?? (addManagedFolderCommand = new AsyncRelayCommand(AddManagedFolderAsync));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IAsyncRelayCommand<FolderItem?> RemoveManagedFolderCommand => removeManagedFolderCommand ?? (removeManagedFolderCommand = new AsyncRelayCommand<FolderItem>(RemoveManagedFolder));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand NavigateToPlaylistsCommand => navigateToPlaylistsCommand ?? (navigateToPlaylistsCommand = new RelayCommand(NavigateToPlaylists));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ToggleSearchCommand => toggleSearchCommand ?? (toggleSearchCommand = new RelayCommand(ToggleSearch));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ToggleMuteCommand => toggleMuteCommand ?? (toggleMuteCommand = new RelayCommand(ToggleMute));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand SearchCommand => searchCommand ?? (searchCommand = new RelayCommand(Search));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<PlaylistViewModel?> PlayPlaylistCommand => playPlaylistCommand ?? (playPlaylistCommand = new RelayCommand<PlaylistViewModel>(PlayPlaylist));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string?> CreatePlaylistCommand => createPlaylistCommand ?? (createPlaylistCommand = new RelayCommand<string>(CreatePlaylist));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> AddToQueueCommand => addToQueueCommand ?? (addToQueueCommand = new RelayCommand<MusicTrack>(AddToQueue));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> RemoveFromQueueCommand => removeFromQueueCommand ?? (removeFromQueueCommand = new RelayCommand<MusicTrack>(RemoveFromQueue));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ClearQueueCommand => clearQueueCommand ?? (clearQueueCommand = new RelayCommand(ClearQueue));

	private RelayCommand? clearUpcomingQueueCommand;
	public IRelayCommand ClearUpcomingQueueCommand => clearUpcomingQueueCommand ?? (clearUpcomingQueueCommand = new RelayCommand(ClearUpcomingQueue));

	private RelayCommand? scrollToCurrentTrackCommand;
	public IRelayCommand ScrollToCurrentTrackCommand => scrollToCurrentTrackCommand ?? (scrollToCurrentTrackCommand = new RelayCommand(RequestScrollToCurrentTrack));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> MoveQueueUpCommand => moveQueueUpCommand ?? (moveQueueUpCommand = new RelayCommand<MusicTrack>(MoveQueueUp));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> MoveQueueDownCommand => moveQueueDownCommand ?? (moveQueueDownCommand = new RelayCommand<MusicTrack>(MoveQueueDown));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> PlayQueueTrackCommand => playQueueTrackCommand ?? (playQueueTrackCommand = new RelayCommand<MusicTrack>(PlayQueueTrack));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand SaveQueueAsPlaylistCommand => saveQueueAsPlaylistCommand ?? (saveQueueAsPlaylistCommand = new RelayCommand(SaveQueueAsPlaylist));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<LyricLine?> SeekToLyricCommand => seekToLyricCommand ?? (seekToLyricCommand = new RelayCommand<LyricLine>(SeekToLyric));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenHiddenFoldersCommand => openHiddenFoldersCommand ?? (openHiddenFoldersCommand = new RelayCommand(OpenHiddenFolders));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand AddHiddenFolderDialogCommand => addHiddenFolderDialogCommand ?? (addHiddenFolderDialogCommand = new RelayCommand(AddHiddenFolderDialog));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<HiddenFolder?> RemoveHiddenFolderCommand => removeHiddenFolderCommand ?? (removeHiddenFolderCommand = new RelayCommand<HiddenFolder>(RemoveHiddenFolder));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenHiddenFilesCommand => openHiddenFilesCommand ?? (openHiddenFilesCommand = new RelayCommand(OpenHiddenFiles));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> UnhideTrackCommand => unhideTrackCommand ?? (unhideTrackCommand = new RelayCommand<MusicTrack>(UnhideTrack));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> HideTrackCommand => hideTrackCommand ?? (hideTrackCommand = new RelayCommand<MusicTrack>(HideTrack));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand UnhideAllTracksCommand => unhideAllTracksCommand ?? (unhideAllTracksCommand = new RelayCommand(UnhideAllTracks));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand AddHiddenFilesDialogCommand => addHiddenFilesDialogCommand ?? (addHiddenFilesDialogCommand = new RelayCommand(AddHiddenFilesDialog));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenScanSettingsCommand => openScanSettingsCommand ?? (openScanSettingsCommand = new RelayCommand(OpenScanSettings));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand AddScanFolderDialogCommand => addScanFolderDialogCommand ?? (addScanFolderDialogCommand = new RelayCommand(AddScanFolderDialog));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string?> RemoveScanFolderCommand => removeScanFolderCommand ?? (removeScanFolderCommand = new RelayCommand<string>(RemoveScanFolder));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IAsyncRelayCommand OpenDuplicateFinderCommand => openDuplicateFinderCommand ?? (openDuplicateFinderCommand = new AsyncRelayCommand(OpenDuplicateFinderAsync));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> DeleteDuplicateCommand => deleteDuplicateCommand ?? (deleteDuplicateCommand = new RelayCommand<MusicTrack>(DeleteDuplicate));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IAsyncRelayCommand OpenDeletedMusicCommand => openDeletedMusicCommand ?? (openDeletedMusicCommand = new AsyncRelayCommand(OpenDeletedMusicAsync));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> RemoveDeletedTrackCommand => removeDeletedTrackCommand ?? (removeDeletedTrackCommand = new RelayCommand<MusicTrack>(RemoveDeletedTrack));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ClearAllDeletedCommand => clearAllDeletedCommand ?? (clearAllDeletedCommand = new RelayCommand(ClearAllDeleted));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IAsyncRelayCommand OpenMusicSelectCommand => openMusicSelectCommand ?? (openMusicSelectCommand = new AsyncRelayCommand(OpenMusicSelectAsync));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IAsyncRelayCommand OpenMusicSetEditCommand => openMusicSetEditCommand ?? (openMusicSetEditCommand = new AsyncRelayCommand(OpenMusicSetEditAsync));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenPlaylistEditCommand => openPlaylistEditCommand ?? (openPlaylistEditCommand = new RelayCommand(OpenPlaylistEdit));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<PlaylistViewModel?> MovePlaylistUpCommand => movePlaylistUpCommand ?? (movePlaylistUpCommand = new RelayCommand<PlaylistViewModel>(MovePlaylistUp));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<PlaylistViewModel?> MovePlaylistDownCommand => movePlaylistDownCommand ?? (movePlaylistDownCommand = new RelayCommand<PlaylistViewModel>(MovePlaylistDown));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenPlaylistSelectCommand => openPlaylistSelectCommand ?? (openPlaylistSelectCommand = new RelayCommand(OpenPlaylistSelect));

	// Raised when "Add to playlist" is requested while a view is attached:
	// the view shows its glass modal instead of the legacy full-page
	// playlist_select route. Completed fires after the tracks were added.
	public event Action? AddToPlaylistRequested;

	public event Action? AddToPlaylistCompleted;

	public bool AddToPlaylistViaOverlay { get; private set; }

	public void CancelAddToPlaylist()
	{
		PendingTracksToAdd = null;
		AddToPlaylistViaOverlay = false;
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<PlaylistViewModel?> SelectPlaylistForAddCommand => selectPlaylistForAddCommand ?? (selectPlaylistForAddCommand = new RelayCommand<PlaylistViewModel>(SelectPlaylistForAdd));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<PlaylistViewModel?> DeletePlaylistCommand => deletePlaylistCommand ?? (deletePlaylistCommand = new RelayCommand<PlaylistViewModel>(DeletePlaylist));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<(PlaylistViewModel vm, string newName)> RenamePlaylistCommand => renamePlaylistCommand ?? (renamePlaylistCommand = new RelayCommand<(PlaylistViewModel, string)>(RenamePlaylist));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> OpenEditTagsCommand => openEditTagsCommand ?? (openEditTagsCommand = new RelayCommand<MusicTrack>(OpenEditTags));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand SaveEditTagsCommand => saveEditTagsCommand ?? (saveEditTagsCommand = new RelayCommand(SaveEditTags));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenBatchEditCommand => openBatchEditCommand ?? (openBatchEditCommand = new RelayCommand(OpenBatchEdit));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string?> BatchSetArtistCommand => batchSetArtistCommand ?? (batchSetArtistCommand = new RelayCommand<string>(BatchSetArtist));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenAlbumGetterCommand => openAlbumGetterCommand ?? (openAlbumGetterCommand = new RelayCommand(OpenAlbumGetter));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand SearchAlbumArtCommand => searchAlbumArtCommand ?? (searchAlbumArtCommand = new RelayCommand(SearchAlbumArt));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenAlbumSaveCommand => openAlbumSaveCommand ?? (openAlbumSaveCommand = new RelayCommand(OpenAlbumSave));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand SaveAlbumArtCommand => saveAlbumArtCommand ?? (saveAlbumArtCommand = new RelayCommand(SaveAlbumArt));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenAudioEditorCommand => openAudioEditorCommand ?? (openAudioEditorCommand = new RelayCommand(OpenAudioEditor));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenLrcEditCommand => openLrcEditCommand ?? (openLrcEditCommand = new RelayCommand(OpenLrcEdit));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand SaveLrcEditCommand => saveLrcEditCommand ?? (saveLrcEditCommand = new RelayCommand(SaveLrcEdit));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenSleepTimerCommand => openSleepTimerCommand ?? (openSleepTimerCommand = new RelayCommand(OpenSleepTimer));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string?> SetSleepTimerCommand => setSleepTimerCommand ?? (setSleepTimerCommand = new RelayCommand<string>(SetSleepTimer));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand CancelSleepTimerCommand => cancelSleepTimerCommand ?? (cancelSleepTimerCommand = new RelayCommand(CancelSleepTimer));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> OpenTrackInfoCommand => openTrackInfoCommand ?? (openTrackInfoCommand = new RelayCommand<MusicTrack>(OpenTrackInfo));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand CloseTrackInfoCommand => closeTrackInfoCommand ?? (closeTrackInfoCommand = new RelayCommand(CloseTrackInfo));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ToggleSortMenuCommand => toggleSortMenuCommand ?? (toggleSortMenuCommand = new RelayCommand(ToggleSortMenu));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenSortMenuCommand => openSortMenuCommand ?? (openSortMenuCommand = new RelayCommand(OpenSortMenu));


	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string?> SelectSortOptionCommand => selectSortOptionCommand ?? (selectSortOptionCommand = new RelayCommand<string>(SelectSortOption));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IAsyncRelayCommand RefreshMetadataCommand => refreshMetadataCommand ?? (refreshMetadataCommand = new AsyncRelayCommand(RefreshMetadataAsync));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand ToggleSongsSectionCommand => toggleSongsSectionCommand ?? (toggleSongsSectionCommand = new RelayCommand(ToggleSongsSection));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> ToggleTrackFavoriteCommand => toggleTrackFavoriteCommand ?? (toggleTrackFavoriteCommand = new RelayCommand<MusicTrack>(ToggleTrackFavorite));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> PlayNextCommand => playNextCommand ?? (playNextCommand = new RelayCommand<MusicTrack>(PlayNext));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> EnqueueCommand => enqueueCommand ?? (enqueueCommand = new RelayCommand<MusicTrack>(Enqueue));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> SetRingtoneCommand => setRingtoneCommand ?? (setRingtoneCommand = new RelayCommand<MusicTrack>(SetRingtone));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> TrimAudioCommand => trimAudioCommand ?? (trimAudioCommand = new RelayCommand<MusicTrack>(TrimAudio));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> ShareTrackCommand => shareTrackCommand ?? (shareTrackCommand = new RelayCommand<MusicTrack>(ShareTrack));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<MusicTrack?> DeleteTrackFromLibraryCommand => deleteTrackFromLibraryCommand ?? (deleteTrackFromLibraryCommand = new RelayCommand<MusicTrack>(DeleteTrackFromLibrary));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IAsyncRelayCommand OpenLyricListCommand => openLyricListCommand ?? (openLyricListCommand = new AsyncRelayCommand(OpenLyricListAsync));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string?> BindLyricFileCommand => bindLyricFileCommand ?? (bindLyricFileCommand = new RelayCommand<string>(BindLyricFile));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenStatusBarLyricsCommand => openStatusBarLyricsCommand ?? (openStatusBarLyricsCommand = new RelayCommand(OpenStatusBarLyrics));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenThemeGalleryCommand => openThemeGalleryCommand ?? (openThemeGalleryCommand = new RelayCommand(OpenThemeGallery));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string?> ApplyThemeCommand => applyThemeCommand ?? (applyThemeCommand = new RelayCommand<string>(ApplyTheme));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand OpenThemeEditorCommand => openThemeEditorCommand ?? (openThemeEditorCommand = new RelayCommand(OpenThemeEditor));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<WallpaperItem?> SelectWallpaperCommand => selectWallpaperCommand ?? (selectWallpaperCommand = new RelayCommand<WallpaperItem>(SelectWallpaper));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string?> SelectWallpaperCategoryCommand => selectWallpaperCategoryCommand ?? (selectWallpaperCategoryCommand = new RelayCommand<string>(SelectWallpaperCategory));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string?> OpenGenreTracksCommand => openGenreTracksCommand ?? (openGenreTracksCommand = new RelayCommand<string>(OpenGenreTracks));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<string?> OpenFolderTracksCommand => openFolderTracksCommand ?? (openFolderTracksCommand = new RelayCommand<string>(OpenFolderTracks));

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.RelayCommandGenerator", "8.4.0.0")]
	[ExcludeFromCodeCoverage]
	public IRelayCommand<object?> SetOutputDeviceCommand => setOutputDeviceCommand ?? (setOutputDeviceCommand = new RelayCommand<object>(SetOutputDevice));
	private void SetPlayingPage(object? page)
	{
		CurrentlyPlayingPage result;
		if (page is CurrentlyPlayingPage currentlyPlayingPage)
		{
			CurrentlyPlayingPage = currentlyPlayingPage;
		}
		else if (page is string value && Enum.TryParse<CurrentlyPlayingPage>(value, ignoreCase: true, out result))
		{
			CurrentlyPlayingPage = result;
		}
	}

	public void ApplySwipe(int horizontalDelta)
	{
		CurrentlyPlayingPage currentlyPlayingPage = CurrentlyPlayingPage switch
		{
			CurrentlyPlayingPage.AlbumArt => (horizontalDelta < 0) ? CurrentlyPlayingPage.Lyrics : CurrentlyPlayingPage.Visualizer, 
			CurrentlyPlayingPage.Visualizer => (horizontalDelta >= 0) ? CurrentlyPlayingPage.Visualizer : CurrentlyPlayingPage.AlbumArt, 
			CurrentlyPlayingPage.Lyrics => (horizontalDelta <= 0) ? CurrentlyPlayingPage.Lyrics : CurrentlyPlayingPage.AlbumArt, 
			_ => CurrentlyPlayingPage.AlbumArt, 
		};
		if (currentlyPlayingPage != CurrentlyPlayingPage)
		{
			CurrentlyPlayingPage = currentlyPlayingPage;
		}
	}

	public void LoadTabData(string tab)
	{
		if (IsInitializing)
			return;

		switch (tab)
		{
		case "albums":
			if (Albums.Count == 0)
			{
				LoadAlbums();
			}
			break;
		case "artists":
			if (Artists.Count == 0)
			{
				LoadArtists();
			}
			break;
		case "genres":
			if (Genres.Count == 0)
			{
				LoadGenres();
			}
			break;
		case "folders":
			if (Folders.Count == 0)
			{
				LoadFolders();
			}
			break;
		case "songs":
			if (Tracks.Count == 0)
			{
				LoadLibrary();
			}
			break;
		}
	}

	private static void PerfTabData(string tab, int count)
	{
		try
		{
			if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST") == "1")
				LogHelper.LogInfo($"TAB-DATA {tab} count={count} relMs={MusicPlayer.Views.SmoothScrollHelper.TabRelMs():0}");
		}
		catch { }
	}

	// Generation counter per target collection — a newer fill on the same collection invalidates an older one,
	// while allowing Albums, Artists, etc. to load concurrently without cancelling each other.
	private readonly System.Collections.Concurrent.ConcurrentDictionary<object, int> _tabFillGens = new();

	/// <summary>
	/// Publishes a fully prepared list with one Reset on the UI thread.
	///
	/// This used to add 12 items per rendered frame so a non-virtualizing panel
	/// would not realize every tile in one pass. Artists and Albums now use
	/// VirtualizingBalancedPanel, so the expensive layout is bounded by the
	/// viewport instead of the item count. Keeping the old Add-per-item path only
	/// added N CollectionChanged notifications and repeated layout passes; one
	/// Reset lets the virtualizing panel generate the visible containers once.
	/// The generation counter still prevents a stale load from overwriting a
	/// newer one.
	/// </summary>
	private async Task ReplaceAllChunkedAsync(BulkObservableCollection<MusicTrack> target, List<MusicTrack> items)
	{
		int gen = _tabFillGens.AddOrUpdate(target, 1, (_, current) => current + 1);
		try
		{
			await DispatchAsync(delegate
			{
				if (_tabFillGens.TryGetValue(target, out int currentGen) && gen == currentGen)
					target.ReplaceAll(items);
			});
		}
		catch
		{
		}
	}

	public ObservableCollection<MusicTrack> GetCurrentViewSource()
	{
		return CurrentView switch
		{
			"recent" => RecentPlayTracks, 
			"recent_add" => RecentAddTracks, 
			"most_played" => MostPlayedTracks, 
			"favorites" => FavoriteTracks, 
			"folder_detail" => FolderDetailTracks, 
			_ => Tracks, 
		};
	}

	public MainViewModel(PlaybackService playback, DatabaseService db, SettingsService settings, MusicScanner scanner, AlbumArtLoader albumArt, ArtistImageService artistImages, LyricsFileService lyricsFiles, ILogger<MainViewModel> logger, WindowsIntegrationService? winIntegration = null)
	{
		_playback = playback;
		_db = db;
		_settings = settings;
		_scanner = scanner;
		_albumArt = albumArt;
		_artistImages = artistImages;
		_lyricsFiles = lyricsFiles;
		_logger = logger;
		_winIntegration = winIntegration;
		_backgroundTaskRegistry = new BackgroundTaskRegistry(logger);
		_uiOps = new UiOperationTracker(logger);
		// Initial empty-state gating: the first songs tab is loading until
		// InitializeAsync finishes. Track that transition without modifying
		// InitializeAsync itself.
		PropertyChanged += (sender, args) =>
		{
			if (args.PropertyName == nameof(IsInitializing) && !IsInitializing)
			{
				int loadGeneration = BeginTabLoad("tab:songs");
				EndTabLoad("tab:songs", loadGeneration);
			}
		};
		EqPreset[] presets = EqPreset.Presets;
		foreach (EqPreset item in presets)
		{
			EqPresets.Add(item);
		}
		WireAudioEvents();
		InitializeHomeCards();
		Tracks.CollectionChanged += delegate
		{
			OnPropertyChanged("HasNoMusic");
		};
		MostPlayedTracks.CollectionChanged += delegate
		{
			OnPropertyChanged("HasNoMusic");
		};
		RecentAddTracks.CollectionChanged += delegate
		{
			OnPropertyChanged("HasNoMusic");
		};
		FavoriteTracks.CollectionChanged += delegate
		{
			OnPropertyChanged("HasNoMusic");
		};
		RecentPlayTracks.CollectionChanged += delegate
		{
			OnPropertyChanged("HasNoMusic");
		};
		Folders.CollectionChanged += delegate
		{
			// "No folders yet" must appear immediately when the last folder
			// is removed (both the standalone page and the Folders tab).
			OnPropertyChanged("HasNoMusic");
		};
		FolderDetailTracks.CollectionChanged += delegate
		{
			OnPropertyChanged("HasNoMusic");
			if (!_suppressFolderDetailUnifiedRefresh)
				RefreshFolderDetailUnifiedRows();
		};
		FolderDetailSubfolders.CollectionChanged += delegate
		{
			OnPropertyChanged("HasNoMusic");
			if (!_suppressFolderDetailUnifiedRefresh)
				RefreshFolderDetailUnifiedRows();
		};
		SearchResults.CollectionChanged += delegate
		{
			OnPropertyChanged("HasNoMusic");
			OnPropertyChanged("HasNoSearchResults");
			RefreshFolderDetailUnifiedRows();
		};
	}

	private sealed record StartupLibraryDelta(
		int Added,
		int Modified,
		int Removed,
		bool FirstEmptyLibraryInitialization,
		bool Inconclusive)
	{
		public bool RequiresScan => Added > 0 || Modified > 0 || Removed > 0 || FirstEmptyLibraryInitialization || Inconclusive;
		public static StartupLibraryDelta InconclusiveMatch() => new(0, 0, 0, false, true);
	}

	/// <summary>
	/// Directory-metadata-only verification (never tags/artwork). An unchanged
	/// library skips the full rescan; a changed one keeps the authoritative
	/// incremental + conservative-prune scanner.
	/// </summary>
	private async Task<StartupLibraryDelta> CheckStartupLibraryDeltaAsync(CancellationToken token)
	{
		List<MusicTrack> persistedTracks = await Task.Run(() => _db.GetAllTracks(), token);
		var persistedByPath = new Dictionary<string, MusicTrack>(StringComparer.OrdinalIgnoreCase);
		foreach (var track in persistedTracks)
		{
			if (string.IsNullOrWhiteSpace(track.FilePath)) continue;
			persistedByPath[NormalizeStartupPath(track.FilePath)] = track;
		}

		var currentFiles = new List<string>();
		bool inconclusive = false;
		var scanRoots = GetStartupScanRoots(out bool rootsInconclusive);
		inconclusive |= rootsInconclusive;
		if (scanRoots.Count == 0 && persistedByPath.Count > 0) inconclusive = true;

		foreach (string folder in scanRoots)
		{
			token.ThrowIfCancellationRequested();
			if (string.IsNullOrWhiteSpace(folder)) continue;
			if (!Directory.Exists(folder)) { inconclusive = true; continue; }
			try
			{
				foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
				{
					token.ThrowIfCancellationRequested();
					if (MusicScanner.IsMusicFile(file)) currentFiles.Add(NormalizeStartupPath(file));
				}
			}
			catch (OperationCanceledException) { throw; }
			catch { inconclusive = true; } // cannot prove no changes; scanner retries safely
		}

		currentFiles = currentFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		int added = 0, modified = 0, removed = 0;
		foreach (string file in currentFiles)
		{
			if (!persistedByPath.TryGetValue(file, out var existing))
			{
				added++;
				continue;
			}
			try
			{
				var info = new FileInfo(file);
				if (!info.Exists) continue;
				bool sizeChanged = existing.FileSize != info.Length;
				bool timeChanged;
				try
				{
					timeChanged = Math.Abs((info.LastWriteTimeUtc - DateTimeOffset.FromUnixTimeSeconds(existing.DateModified).UtcDateTime).TotalSeconds) > 2;
				}
				catch { timeChanged = true; }
				if (sizeChanged || timeChanged) modified++;
			}
			catch { inconclusive = true; }
		}

		foreach (var path in persistedByPath.Keys)
		{
			if (!System.IO.File.Exists(path)) removed++;
		}

		bool firstEmptyLibraryInitialization = persistedByPath.Count == 0 && (currentFiles.Count > 0 || inconclusive);
		return new StartupLibraryDelta(added, modified, removed, firstEmptyLibraryInitialization, inconclusive);
	}

	private IReadOnlyList<string> GetStartupScanRoots(out bool inconclusive)
	{
		inconclusive = false;
		// Strictly the active managed folders: never scan a default/legacy
		// folder when none are managed (that resurrected deleted tracks).
		var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var managed in _db.GetManagedFolders())
			if (!string.IsNullOrWhiteSpace(managed.Path)) folders.Add(managed.Path);

		var roots = new List<string>();
		foreach (string folder in folders.OrderBy(path => path.Length))
		{
			string normalized;
			try
			{
				normalized = Path.GetFullPath(folder.Trim())
					.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			}
			catch { inconclusive = true; continue; }
			if (!roots.Any(root => PathContainment.IsWithin(normalized, root))) roots.Add(normalized);
		}
		return roots;
	}

	private static string NormalizeStartupPath(string path)
	{
		try { return Path.GetFullPath(path.Trim()); }
		catch { return path.Trim(); }
	}

	public async Task InitializeAsync(Action<string>? statusCallback = null, CancellationToken cancellationToken = default)
	{
		// Initialization is one UI-scoped operation: shutdown either waits for it
		// to finish or cancels it, but never disposes DI services underneath it.
		var _startupSw = System.Diagnostics.Stopwatch.StartNew();
		LogHelper.LogInfo("[StartupPerf] InitializeAsync start");
		using var operation = _uiOps.TryBegin(nameof(InitializeAsync));
		if (operation == null) return;
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _uiOps.Token);
		CancellationToken token = linked.Token;

		statusCallback?.Invoke("Loading settings...");
		await Task.Run(delegate
		{
			LoadSettings();
		});
		LogHelper.LogInfo($"[StartupPerf] LoadSettings done totalMs={_startupSw.ElapsedMilliseconds}");
		if (token.IsCancellationRequested) return;
		statusCallback?.Invoke("Loading library...");
		await Task.Run(delegate
		{
			// Zero managed folders means the library is intentionally empty:
			// purge leftovers so ghosts can never resurface. Otherwise keep the
			// non-destructive orphan cleanup.
			if (_db.GetManagedFolders().Count == 0)
				_db.PurgeAllTracksAndDependents();
			else
				_db.CleanOrphanTracks();
		});
		LogHelper.LogInfo($"[StartupPerf] CleanOrphanTracks done totalMs={_startupSw.ElapsedMilliseconds}");
		if (token.IsCancellationRequested) return;
		InvalidateManagedTracksSnapshot();
		List<MusicTrack> tracksBeforeRefresh = await GetManagedTracksSnapshotAsync();
		Dictionary<int, HashSet<int>> playlistTrackMembership = await Task.Run(SnapshotPlaylistTrackMembership);
		if (token.IsCancellationRequested) return;

		StartupLibraryDelta startupDelta;
		try
		{
			startupDelta = await CheckStartupLibraryDeltaAsync(token);
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
		catch (Exception ex)
		{
			LogHelper.LogInfo($"[StartupPerf] Startup library verification failed; syncing conservatively: {ex.Message}");
			startupDelta = StartupLibraryDelta.InconclusiveMatch();
		}

		// Only a changed/first/inconclusive library shows the scan status and
		// runs the authoritative refresh. An unchanged library hydrates the
		// persisted index immediately (zero scan/tag/artwork work).
		if (startupDelta.RequiresScan)
		{
			statusCallback?.Invoke(startupDelta.FirstEmptyLibraryInitialization
				? "Scanning folders..."
				: "Updating changed music files...");
		}

		(int Added, int Updated, int Removed) scanResult = startupDelta.RequiresScan
			? await _scanner.RefreshAndSyncLibraryAsync(token)
			: (0, 0, 0);
		InvalidateManagedTracksSnapshot();
		List<MusicTrack> activeStartupTracks = await GetManagedTracksSnapshotAsync();
		HashSet<string> activeStartupPaths = BuildActiveTrackPathSet(activeStartupTracks);
		HashSet<int> activeStartupTrackIds = activeStartupTracks.Select(track => track.Id).ToHashSet();
		HashSet<int> removedStartupTrackIds = FindRemovedTrackIds(tracksBeforeRefresh, activeStartupPaths, activeStartupTrackIds);
		if (removedStartupTrackIds.Count > 0)
			await Task.Run(() => PurgePlaylistTrackReferences(removedStartupTrackIds, playlistTrackMembership));
		LogHelper.LogInfo($"[StartupPerf] Library verification scan={startupDelta.RequiresScan} added={startupDelta.Added} modified={startupDelta.Modified} removed={startupDelta.Removed} totalMs={_startupSw.ElapsedMilliseconds}");
		_logger.LogInformation(
			"Library refresh completed: added={Added}, updated={Updated}, removed={Removed}",
			scanResult.Added, scanResult.Updated, scanResult.Removed);
		if (token.IsCancellationRequested) return;
		if (startupDelta.RequiresScan)
		{
			await Task.Run(() => _scanner.BackfillDateAdded());
			LogHelper.LogInfo($"[StartupPerf] BackfillDateAdded done totalMs={_startupSw.ElapsedMilliseconds}");
		}
		if (token.IsCancellationRequested) return;
		Task<(int TrackCount, int FolderCount, int FavoriteCount, int RecentPlayCount, int RecentAddCount, int MostPlayedCount)> countsTask = Task.Run(() => _db.GetAllCounts());
		string startupSortOrder = LibrarySortOrder;
		bool startupSortDescending = IsLibrarySortDescending;
		List<MusicTrack> startupSnapshot = await GetManagedTracksSnapshotAsync();
		Task<List<MusicTrack>> tracksTask = Task.Run(() => SortItems(startupSnapshot, LibrarySortCollection.Tracks, startupSortOrder, startupSortDescending).Take(5000).ToList());
		await Task.WhenAll(countsTask, tracksTask);
		LogHelper.LogInfo($"[StartupPerf] Counts/Tracks loaded totalMs={_startupSw.ElapsedMilliseconds}");
		if (token.IsCancellationRequested) return;
		(int TrackCount, int FolderCount, int FavoriteCount, int RecentPlayCount, int RecentAddCount, int MostPlayedCount) counts = countsTask.Result;
		List<MusicTrack> sortedTracks = tracksTask.Result;
		await DispatchAsync(delegate
		{
			if (HomeCards.Count >= 6)
			{
				HomeCards[0].Count = counts.TrackCount.ToString();
				HomeCards[1].Count = counts.FolderCount.ToString();
				HomeCards[2].Count = counts.FavoriteCount.ToString();
				HomeCards[3].Count = counts.RecentPlayCount.ToString();
				HomeCards[4].Count = counts.RecentAddCount.ToString();
				HomeCards[5].Count = counts.MostPlayedCount.ToString();
			}
		});
		if (token.IsCancellationRequested) return;
		await Task.Yield();
		if (token.IsCancellationRequested) return;
		await DispatchAsync(delegate
		{
			Tracks.ReplaceAll(sortedTracks);
		});
		if (token.IsCancellationRequested) return;
		statusCallback?.Invoke("Loading artists...");
		try
		{
			_preloadedArtistResult = await BuildArtistItemsAsync();
		}
		catch
		{
		}
		LogHelper.LogInfo($"[StartupPerf] BuildArtistItemsAsync done totalMs={_startupSw.ElapsedMilliseconds}");
		if (token.IsCancellationRequested) return;
		List<KeyValuePair<string, string>>? preloadedArtistImages = _preloadedArtistResult?.CachedImages;
		if (preloadedArtistImages != null && preloadedArtistImages.Count > 0)
		{
			statusCallback?.Invoke("Loading artist art...");
			foreach (var item in preloadedArtistImages)
			{
				ArtistImages[item.Key] = item.Value;
			}
			// Decode lazily when a visible artist card binds; no startup batch.
		}
		LogHelper.LogInfo($"[StartupPerf] PreloadArtistImages done totalMs={_startupSw.ElapsedMilliseconds}");
		if (token.IsCancellationRequested) return;

		// Build only the tab on screen; every other library tab stays lazy and
		// is cached after its first visit (no startup multi-tab prewarm spike).
		Task currentTabLoad = SelectedLibraryTab switch
		{
			"artists" => LoadArtistsAsync(),
			"albums" => LoadAlbumsAsync(),
			"genres" => LoadGenresAsync(),
			"folders" => LoadFoldersAsync(token),
			_ => Task.CompletedTask
		};
		await currentTabLoad;
		if (token.IsCancellationRequested) return;
		GC.Collect(0);
		LoadPlaylists();
		RestoreQueueOnStartup();
		Queue.CollectionChanged += (_, _) => UpdateQueueSummary();
		UpdateQueueSummary();
		IsInitializing = false;
		LogHelper.LogInfo($"[StartupPerf] InitializeAsync complete totalMs={_startupSw.ElapsedMilliseconds}");
		// No eager post-splash work here: artwork and artist portraits load
		// lazily only for cards/rows the user actually brings into view.
	}

	private bool StartTrackedBackgroundTask(string name, Func<CancellationToken, Task> operation)
	{
		return _backgroundTaskRegistry.TryStart(name, operation);
	}

	public void CancelBackgroundTasks()
	{
		_backgroundTaskRegistry.Cancel();
	}

	public Task StopBackgroundTasksAsync()
	{
		return _backgroundTaskRegistry.StopAsync();
	}

	/// <summary>
	/// Ordered, idempotent shutdown used by the window. Every stage that can
	/// touch a DI service is stopped or awaited before the container is
	/// disposed. Each stage is bounded; a timeout is logged as a failure and
	/// never treated as proof that the work stopped.
	/// </summary>
	public Task<ApplicationShutdownResult> ShutdownAsync()
	{
		lock (_shutdownGate)
		{
			return _shutdownTask ??= ShutdownCoreAsync();
		}
	}

	private async Task<ApplicationShutdownResult> ShutdownCoreAsync()
	{
		// Reject new work as early as possible, before awaiting anything.
		_uiOps.BeginShutdown();
		_backgroundTaskRegistry.BeginShutdown();
		CancelWallpaperPreload();
		// Stop dispatcher-based delayed work on the calling (UI) thread before
		// any awaited stage. Cancellation is requested first; disposal happens
		// only after scoped tasks have finished.
		StopDispatcherTimer(ref _sleepTimerTicker);
		StopDispatcherTimer(ref _themeEditBlurTimer);
		StopDispatcherTimer(ref _lyricAdvanceTimer);
		StopDispatcherTimer(ref _sidebarToggleUnlockTimer);
		_isSidebarToggleBusy = false;
		StopTransientTimers();
		TryCancel(_sleepTimerCts);
		TryCancel(_searchCts);
		TryCancel(_lyricsLoadCts);

		var pendingOperations = new List<string>();
		var retainedResources = new List<string>();
		bool uiStopped = true;
		bool backgroundStopped = true;
		bool wallpaperStopped = true;
		bool audioTimedOut = false;
		AudioShutdownResult? audioResult = null;
		string? failureReason = null;
		ShutdownOutcome outcome = ShutdownOutcome.Completed;
		bool canDispose = true;

		try
		{
			uiStopped = await _uiOps.StopAsync(UiOperationShutdownTimeout).ConfigureAwait(false);
			if (!uiStopped)
			{
				canDispose = false;
				outcome = ShutdownOutcome.Pending;
				_logger.LogError(
					"UI operations did not finish within {Timeout}; continuing shutdown without assuming they stopped.",
					UiOperationShutdownTimeout);
				pendingOperations.AddRange(_uiOps.GetPendingOperationNames());
			}

			backgroundStopped = await _backgroundTaskRegistry
				.StopAsync(BackgroundShutdownTimeout)
				.ConfigureAwait(false);
			if (!backgroundStopped)
			{
				canDispose = false;
				outcome = ShutdownOutcome.Pending;
				_logger.LogError(
					"Background tasks did not finish within {Timeout}; continuing shutdown without assuming they stopped.",
					BackgroundShutdownTimeout);
				pendingOperations.AddRange(_backgroundTaskRegistry.GetPendingTaskNames());
			}

			wallpaperStopped = await StopWallpaperPreloadsAsync(TimeSpan.FromSeconds(5))
				.ConfigureAwait(false);
			if (!wallpaperStopped)
			{
				canDispose = false;
				outcome = ShutdownOutcome.Pending;
				pendingOperations.Add("WallpaperDecodeCache.Preload");
			}

			Task<AudioShutdownResult> audioShutdown = _playback.Engine.ShutdownAsync();
			Task completed = await Task.WhenAny(audioShutdown, Task.Delay(AudioShutdownWaitTimeout))
				.ConfigureAwait(false);
			if (completed != audioShutdown)
			{
				audioTimedOut = true;
				canDispose = false;
				outcome = ShutdownOutcome.Pending;
				_logger.LogError(
					"Audio engine shutdown did not finish within {Timeout}; resources were not assumed released.",
					AudioShutdownWaitTimeout);
				pendingOperations.Add("AudioEngine.Shutdown");
				retainedResources.Add("AudioEngine: shutdown pending");
			}
			else
			{
				audioResult = await audioShutdown.ConfigureAwait(false);
				if (audioResult.Outcome != AudioShutdownOutcome.Completed)
				{
					canDispose = false;
					outcome = ShutdownOutcome.Quarantined;
					_logger.LogError(
						"Audio engine shutdown outcome={Outcome} readers={Readers} devices={Devices}: {Reason}",
						audioResult.Outcome, audioResult.QuarantinedReaders, audioResult.QuarantinedDevices, audioResult.QuarantineReason);
					if (audioResult.QuarantinedReaders > 0)
					{
						retainedResources.Add($"AudioEngine: {audioResult.QuarantinedReaders} quarantined readers");
					}
					if (audioResult.QuarantinedDevices > 0)
					{
						retainedResources.Add($"AudioEngine: {audioResult.QuarantinedDevices} quarantined devices");
					}
					if (!string.IsNullOrWhiteSpace(audioResult.QuarantineReason))
					{
						retainedResources.Add("AudioEngine: " + audioResult.QuarantineReason);
					}
				}
			}
		}
		catch (Exception ex)
		{
			canDispose = false;
			outcome = ShutdownOutcome.Failed;
			failureReason = ex.Message;
			_logger.LogError(ex, "Audio engine shutdown failed");
		}
		finally
		{
			DisposeCancellationSource(ref _sleepTimerCts);
			DisposeCancellationSource(ref _searchCts);
		}

		if (failureReason != null)
		{
			outcome = ShutdownOutcome.Failed;
		}
		else if (!uiStopped || !backgroundStopped || !wallpaperStopped || audioTimedOut || pendingOperations.Count > 0)
		{
			outcome = ShutdownOutcome.Pending;
		}
		else if (audioResult != null && audioResult.Outcome != AudioShutdownOutcome.Completed)
		{
			outcome = ShutdownOutcome.Quarantined;
		}
		else if (retainedResources.Count > 0)
		{
			outcome = ShutdownOutcome.Quarantined;
		}

		canDispose = outcome == ShutdownOutcome.Completed
			&& pendingOperations.Count == 0;

		return new ApplicationShutdownResult(
			outcome,
			canDispose,
			pendingOperations,
			retainedResources,
			failureReason);
	}

	private static void TryCancel(CancellationTokenSource? source)
	{
		try { source?.Cancel(); }
		catch (ObjectDisposedException) { }
	}

	private static void DisposeCancellationSource(ref CancellationTokenSource? source)
	{
		CancellationTokenSource? value = source;
		source = null;
		try { value?.Dispose(); }
		catch (ObjectDisposedException) { }
	}

	private static void StopDispatcherTimer(ref DispatcherTimer? timer)
	{
		DispatcherTimer? value = timer;
		timer = null;
		if (value == null) return;
		try { value.Stop(); }
		catch (ObjectDisposedException) { }
	}

	private void TrackTransientTimer(DispatcherTimer timer)
	{
		lock (_transientTimerGate) { _transientTimers.Add(timer); }
	}

	private void StopTransientTimers()
	{
		DispatcherTimer[] timers;
		lock (_transientTimerGate)
		{
			timers = _transientTimers.ToArray();
			_transientTimers.Clear();
		}
		foreach (DispatcherTimer timer in timers)
		{
			try { timer.Stop(); }
			catch (ObjectDisposedException) { }
		}
	}

	private async Task RunUpgradeArtistCacheAsync(CancellationToken cancellationToken = default)
	{
		// PERFTEST GATE: Skip artist cache upgrade if MUSICPLAYER_PERFTEST_NOARTISTWARMUP=1 or NOWARMUP=1
		if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_NOARTISTWARMUP") == "1" ||
		    Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_NOWARMUP") == "1")
		{
			LogHelper.LogInfo("[ArtistImages] RunUpgradeArtistCacheAsync SKIPPED (PERFTEST gate)");
			return;
		}

		try
		{
			await MusicPlayer.Views.SmoothScrollHelper.WaitUntilIdleForBackgroundAsync(quietMs: 30000, minAgeMs: 45000, maxWaitMs: int.MaxValue, cancellationToken);
			while (!cancellationToken.IsCancellationRequested)
			{
				bool retry = await RunCancellableWorkWithWatchdogAsync(
					ct => _artistImages.UpgradeExistingCacheAsync(ct),
					() => MusicPlayer.Views.SmoothScrollHelper.IsInteractingNow(),
					cancellationToken);
				if (!retry) break;
				await MusicPlayer.Views.SmoothScrollHelper.WaitUntilIdleForBackgroundAsync(
					quietMs: 30000, minAgeMs: 45000, maxWaitMs: int.MaxValue, cancellationToken);
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// Application shutdown.
		}
	}

	/// <summary>
	/// Runs a cancellable unit of background work with a watchdog, using a
	/// linked token. Both the work and the watchdog are awaited; neither can
	/// outlive this method.
	/// </summary>
	internal static async Task<bool> RunCancellableWorkWithWatchdogAsync(
		Func<CancellationToken, Task> workFactory,
		Func<bool> isInteracting,
		CancellationToken lifetimeToken,
		int pollMs = 400)
		=> await ShellViewModel.RunCancellableWorkWithWatchdogAsync(workFactory, isInteracting, lifetimeToken, pollMs).ConfigureAwait(false);

	private async Task WarmUpAndRefreshAsync(List<MusicTrack> tracks, CancellationToken cancellationToken = default)
	{
		var sw = System.Diagnostics.Stopwatch.StartNew();
		LogHelper.LogInfo("[StartupPerf] WarmUpAndRefresh start");
		// Do not start heavy artwork extraction the moment the loading overlay
		// disappears. Wait for the user to be idle (or for a minimum age) first.
		await MusicPlayer.Views.SmoothScrollHelper.WaitUntilIdleForBackgroundAsync(
			quietMs: 600, minAgeMs: 4000, maxWaitMs: 120000, cancellationToken);
		if (cancellationToken.IsCancellationRequested) return;

		// Process the library in bounded batches so the UI thread and the decode
		// gate are never held by an unbounded run. Each batch is cancellable and
		// is re-run only when the user stops interacting.
		const int batchSize = 32;
		for (int offset = 0; offset < tracks.Count; offset += batchSize)
		{
			if (cancellationToken.IsCancellationRequested) return;
			await MusicPlayer.Views.SmoothScrollHelper.WaitUntilIdleForBackgroundAsync(
				quietMs: 1000, minAgeMs: 0, maxWaitMs: 60000, cancellationToken);
			if (cancellationToken.IsCancellationRequested) return;

			var batch = tracks.Skip(offset).Take(batchSize).ToList();
			bool cancelled = await RunCancellableWorkWithWatchdogAsync(
				ct => _albumArt.WarmUpArtCacheAsync(batch, ct),
				() => MusicPlayer.Views.SmoothScrollHelper.IsInteractingNow(),
				cancellationToken);
			if (cancelled)
			{
				// Retry the same batch after the user goes idle again.
				offset -= batchSize;
				continue;
			}
			LogHelper.LogInfo($"[StartupPerf] WarmUp batch {offset / batchSize + 1} done totalMs={sw.ElapsedMilliseconds}");
		}

		long warmMs = sw.ElapsedMilliseconds;
		// Intentionally no Collection Reset here: covers appear progressively as
		// virtualized containers are (re)created, and the cache is already warm.
		LogHelper.LogInfo($"WARMUP done warmMs={warmMs} totalMs={sw.ElapsedMilliseconds}");
	}

	private Task DispatchAsync(Action action)
	{
		// Shutdown owns the dispatcher lifetime: queued UI work must not complete
		// after (or hang forever because of) a stopped dispatcher.
		if (_uiOps.IsStopping)
		{
			return Task.FromCanceled(new CancellationToken(canceled: true));
		}

		Application? current = Application.Current;
		if (current == null)
		{
			// No WPF application (unit tests / early startup): execute inline so
			// the returned task always reaches a terminal state.
			try
			{
				action();
				return Task.CompletedTask;
			}
			catch (Exception exception)
			{
				return Task.FromException(exception);
			}
		}

		if (current.Dispatcher.HasShutdownStarted || current.Dispatcher.HasShutdownFinished)
		{
			return Task.FromCanceled(new CancellationToken(canceled: true));
		}

		Action action2 = action;
		TaskCompletionSource tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		current.Dispatcher.BeginInvoke((Delegate)(Action)delegate
		{
			try
			{
				action2();
				tcs.SetResult();
			}
			catch (Exception exception)
			{
				tcs.SetException(exception);
			}
		}, Array.Empty<object>());
		return tcs.Task;
	}

	private void WireAudioEvents()
	{
		_playback.Engine.PlaybackStarted += delegate
		{
			Dispatch(delegate
			{
				int currentManagedThreadId = Environment.CurrentManagedThreadId;
				long num = UtilSecondTimestamp();
				IsPlaying = true;
				CurrentTrack = _playback.Engine.CurrentTrack;
				Duration = _playback.Engine.Duration;
				RefreshQueue();
				long num2 = UtilSecondTimestamp();
				UpdateHomeCardCounts();
				_winIntegration?.ReportPlaying();
				App.PreventSleep();
				long num3 = UtilSecondTimestamp();
				LogHelper.LogInfo($"[PLAYBACK] UI Thread={currentManagedThreadId}: PlaybackStarted handler total={num3 - num}ms (fields+queue={num2 - num}ms, cards+sleep={num3 - num2}ms)");
			});
		};
		_playback.Engine.PlaybackPaused += delegate
		{
			Dispatch(delegate
			{
				DispatcherTimer? lyricAdvanceTimer2 = _lyricAdvanceTimer;
				if (lyricAdvanceTimer2 != null)
				{
					lyricAdvanceTimer2.Stop();
				}
				_lyricAdvanceTimer = null;
				IsPlaying = false;
				_winIntegration?.ReportPaused();
				App.AllowSleep();
			});
		};
		_playback.Engine.PlaybackStopped += delegate
		{
			Dispatch(delegate
			{
				DispatcherTimer? lyricAdvanceTimer = _lyricAdvanceTimer;
				if (lyricAdvanceTimer != null)
				{
					lyricAdvanceTimer.Stop();
				}
				_lyricAdvanceTimer = null;
				IsPlaying = false;
				Position = TimeSpan.Zero;
				OnPropertyChanged("PlaybackProgress");
				_winIntegration?.ReportStopped();
				App.AllowSleep();
			});
		};
		_playback.Engine.PositionChanged += delegate(object? _, TimeSpan pos)
		{
			Dispatch(delegate
			{
				if (!IsSeeking)
				{
					Position = pos;
					Duration = _playback.Engine.Duration;
					OnPropertyChanged("PlaybackProgress");
					UpdateLyricProgress(pos);
					_winIntegration?.ReportPositionTick();
				}
			});
		};
		_playback.Engine.TrackChanged += delegate(object? _, MusicTrack track)
		{
			MusicTrack track2 = track;
			Dispatch(delegate
			{
				CurrentTrack = track2;
				IsFavorite = track2?.IsFavorite ?? false;
				LoadLyrics(track2);
				if (track2 != null)
				{
					_winIntegration?.UpdateTrackInfo(track2);
				}
			});
		};
	}

	private void Dispatch(Action action)
	{
		if (_uiOps.IsStopping) return;

		Application? current = Application.Current;
		if (current == null)
		{
			try { action(); }
			catch (Exception exception) { _logger.LogError(exception, "Inline dispatch failed"); }
			return;
		}

		if (current.Dispatcher.HasShutdownStarted || current.Dispatcher.HasShutdownFinished) return;
		current.Dispatcher.BeginInvoke((Delegate)action, Array.Empty<object>());
	}

	private void InitializeHomeCards()
	{
		HomeCards.Clear();
		HomeCards.Add(new HomeCard
		{
			Title = "All Songs",
			IconKey = "Icon.Songs",
			Count = "0",
			TargetView = "songs",
			IsSupported = true
		});
		HomeCards.Add(new HomeCard
		{
			Title = "Folders",
			IconKey = "Icon.Folder",
			Count = "0",
			TargetView = "folders",
			IsSupported = true
		});
		HomeCards.Add(new HomeCard
		{
			Title = "Favorites",
			IconKey = "Icon.Favorite",
			Count = "0",
			TargetView = "favorites",
			IsSupported = true
		});
		HomeCards.Add(new HomeCard
		{
			Title = "Recent Play",
			IconKey = "Icon.Recent",
			Count = "0",
			TargetView = "recent",
			IsSupported = true
		});
		HomeCards.Add(new HomeCard
		{
			Title = "Recent Add",
			IconKey = "Icon.RecentAdd",
			Count = "0",
			TargetView = "recent_add",
			IsSupported = true
		});
		HomeCards.Add(new HomeCard
		{
			Title = "Most Play",
			IconKey = "Icon.MostPlayed",
			Count = "0",
			TargetView = "most_played",
			IsSupported = true
		});
	}
	/// <summary>Claims the sidebar toggle slot. Returns false (silently,
	/// without mutating anything) while a previous toggle is still
	/// transitioning; the one-shot 260ms timer always releases it.</summary>
	public bool TryBeginSidebarToggle()
	{
		if (_isSidebarToggleBusy) return false;
		_isSidebarToggleBusy = true;
		_sidebarToggleUnlockTimer ??= CreateSidebarToggleUnlockTimer();
		_sidebarToggleUnlockTimer.Stop();
		_sidebarToggleUnlockTimer.Start();
		return true;
	}

	private DispatcherTimer CreateSidebarToggleUnlockTimer()
	{
		var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
		timer.Tick += (_, _) =>
		{
			timer.Stop();
			_isSidebarToggleBusy = false;
		};
		return timer;
	}

	private void ToggleDrawer()
	{
		if (!TryBeginSidebarToggle()) return;
		IsDrawerOpen = !IsDrawerOpen;
	}
	private void CloseDrawer()
	{
		IsDrawerOpen = false;
	}
	private void OpenFullPlayer()
	{
		var currentTrackPath = CurrentTrack?.FilePath;
		var trackToLoad = CurrentTrack;
		bool needsLyrics = !string.IsNullOrEmpty(currentTrackPath) &&
			(!string.Equals(_lyricsLoadTrackPath, currentTrackPath, StringComparison.OrdinalIgnoreCase) &&
			 !string.Equals(_lyricsResolvedTrackPath, currentTrackPath, StringComparison.OrdinalIgnoreCase));
		CurrentlyPlayingPage = CurrentlyPlayingPage.AlbumArt;
		ShowFullPlayer = true;
		// Defer lyrics loading so the UI thread is free for the entrance slide animation.
		// LoadLyrics adds items one-by-one to an ObservableCollection on the UI thread,
		// flooding it with CollectionChanged events. Delaying 400ms lets the 280ms slide
		// finish first.
		if (needsLyrics)
		{
			_ = System.Threading.Tasks.Task.Run(async () =>
			{
				await System.Threading.Tasks.Task.Delay(400).ConfigureAwait(false);
				await DispatchAsync(() => LoadLyrics(trackToLoad)).ConfigureAwait(false);
			});
		}
	}
	private void CloseFullPlayer()
	{
		if (ShowLrcEditOverlay) CancelLrcEdit();
		ShowFullPlayer = false;
	}
	private static bool IsFolderView(string? view) =>
		string.Equals(view, "folder_detail", StringComparison.OrdinalIgnoreCase)
		|| string.Equals(view, "folders", StringComparison.OrdinalIgnoreCase);

	private void GoBack()
	{
		if (CloseTopmostOverlay())
		{
			return;
		}
		BeginNavigationToken();
		if (CurrentView == "lrc_editor")
		{
			CleanupLrcEditIfEmpty();
		}
		if (CurrentView == "theme_edit")
		{
			CancelThemeEdit();
			return;
		}
		bool num = ShowFullPlayer || _navigatedFromFullPlayer;
		_navigatedFromFullPlayer = false;
		if (_viewHistory.Count > 0)
		{
			string target = _viewHistory.Pop();
			// Header back is PAGE back: while inside the folder system, never
			// land on another folder route (that bounced to Added Folders or
			// forward into a subfolder). The breadcrumb up-arrow is the only
			// folder-level step-up.
			bool inFolderView = IsFolderView(CurrentView);
			while (inFolderView && _viewHistory.Count > 0 && IsFolderView(target))
				target = _viewHistory.Pop();
			if (inFolderView && IsFolderView(target))
				target = "home"; // history exhausted inside folders
			// Collapse consecutive duplicates left by double-invocations: popping
			// to the view we already show notifies nothing, so the back silently
			// does nothing while a hidden detail page stays invisible (ghost page).
			while (_viewHistory.Count > 0 && string.Equals(target, CurrentView, StringComparison.OrdinalIgnoreCase))
			{
				LogHelper.LogInfo($"GoBack: skipping duplicate history entry '{target}'");
				target = _viewHistory.Pop();
			}
			if (string.Equals(target, CurrentView, StringComparison.OrdinalIgnoreCase))
				LogHelper.LogInfo($"GoBack: no-op, already on '{CurrentView}'");
			else
			{
				if (MusicPlayer.Diagnostics.NavigationProbe.Current == null)
					MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation(CurrentView, target, "Back");
				MusicPlayer.Diagnostics.NavigationProbe.RecordHandlerStarted();
				CurrentView = target;
				MusicPlayer.Diagnostics.NavigationProbe.RecordViewModelStateUpdated();
				// Returning to a folder detail: always rebind from the active
				// folder path so a cancelled/raced load can never leave an
				// empty "0 tracks" page with a blank breadcrumb.
				if (string.Equals(CurrentView, "folder_detail", StringComparison.OrdinalIgnoreCase)
					&& FolderBreadcrumbs.LastOrDefault()?.Path is { Length: > 0 } backFolderPath)
					LoadFolderDetail(backFolderPath);
			}
		}
		else if (CurrentView != "home")
		{
			if (MusicPlayer.Diagnostics.NavigationProbe.Current == null)
				MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation(CurrentView, "home", "Back");
			MusicPlayer.Diagnostics.NavigationProbe.RecordHandlerStarted();
			CurrentView = "home";
			MusicPlayer.Diagnostics.NavigationProbe.RecordViewModelStateUpdated();
		}
		bool flag = num;
		if (flag)
		{
			bool flag2;
			switch (CurrentView)
			{
			case "songs":
			case "artists":
			case "albums":
			case "genres":
			case "folders":
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			flag = flag2;
		}
		if (flag)
		{
			ShowFullPlayer = true;
		}
		// Leaving All Songs ends any in-tab folder drill.
		if (!string.Equals(CurrentView, "songs", StringComparison.OrdinalIgnoreCase))
			CloseAllSongsFolderDrill();
		OnPropertyChanged("CanNavigateBack");
	}



	public bool CloseTopmostOverlay()
	{
		if (ShowNewPlaylistOverlay)
		{
			ShowNewPlaylistOverlay = false;
			return true;
		}
		if (ShowTrackInfo)
		{
			ShowTrackInfo = false;
			return true;
		}
		if (ShowSortMenu)
		{
			ShowSortMenu = false;
			return true;
		}
		if (ShowQueue)
		{
			ShowQueue = false;
			return true;
		}
		if (ShowSoundEffects)
		{
			ShowSoundEffects = false;
			return true;
		}
		if (ShowPlaylistsOverlay)
		{
			ShowPlaylistsOverlay = false;
			return true;
		}
		if (ShowEqualizer)
		{
			ShowEqualizer = false;
			return true;
		}
		if (ShowLyrics)
		{
			ShowLyrics = false;
			return true;
		}
		if (ShowFullPlayer)
		{
			ShowFullPlayer = false;
			return true;
		}
		return false;
	}
	private void PlayPause()
	{
		if (_playback.Engine.CurrentTrack == null && Tracks.Count > 0)
		{
			PlayTrack(Tracks[0]);
		}
		else
		{
			_playback.PlayPause();
		}
	}
	private void Stop()
	{
		_playback.Stop();
	}
	private void Next()
	{
		_playback.Next();
	}
	private void Previous()
	{
		_playback.Previous();
	}
	private void PlayFile(object? pathParam)
	{
		string path = pathParam as string;
		if (path == null || !System.IO.File.Exists(path))
		{
			return;
		}
		string extension = Path.GetExtension(path);
		if (!new string[10] { ".mp3", ".wav", ".flac", ".m4a", ".ogg", ".wma", ".opus", ".aiff", ".ape", ".ac3" }.Contains<string>(extension, StringComparer.OrdinalIgnoreCase))
		{
			return;
		}
		MusicTrack musicTrack = Tracks.FirstOrDefault((MusicTrack t) => string.Equals(t.FilePath, path, StringComparison.OrdinalIgnoreCase));
		if (musicTrack != null)
		{
			_playback.PlayTrack(musicTrack);
			return;
		}
		// Hidden rows are not in Tracks: resolve canonically by path so a
		// dropped hidden file neither plays nor gets a duplicate inserted row.
		var existingByPath = _db.GetTrackByPath(path);
		if (existingByPath != null)
		{
			if (!existingByPath.IsHidden)
				_playback.PlayTrack(existingByPath);
			return;
		}
		try
		{
			using TagLib.File file = TagLib.File.Create(path);
			FileInfo fileInfo = new FileInfo(path);
			MusicTrack musicTrack2 = new MusicTrack
			{
				Title = (file.Tag.Title ?? Path.GetFileNameWithoutExtension(path)),
				Artist = (file.Tag.FirstPerformer ?? "Unknown Artist"),
				Album = (file.Tag.Album ?? "Unknown Album"),
				AlbumArtist = (file.Tag.FirstAlbumArtist ?? ""),
				Genre = (file.Tag.FirstGenre ?? ""),
				Year = (int)file.Tag.Year,
				TrackNumber = (int)file.Tag.Track,
				DiscNumber = (int)file.Tag.Disc,
				FilePath = path,
				Duration = (long)file.Properties.Duration.TotalMilliseconds,
				FileSize = fileInfo.Length,
				Bitrate = file.Properties.AudioBitrate,
				SampleRate = file.Properties.AudioSampleRate,
				Channels = file.Properties.AudioChannels,
				DateAdded = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
				DateModified = new DateTimeOffset(fileInfo.LastWriteTime).ToUnixTimeSeconds()
			};
			_db.InsertOrIgnoreTrack(musicTrack2);
			Tracks.Add(musicTrack2);
			_playback.PlayTrack(musicTrack2);
		}
		catch (Exception exception)
		{
			_logger.LogError(exception, "Error playing dropped file: {Path}", path);
		}
	}
	private void PlayFiles(object? pathsParam)
	{
		if (!(pathsParam is IEnumerable<string> source))
		{
			return;
		}
		List<string> list = source.ToList();
		if (list.Count == 0)
		{
			return;
		}
		foreach (string item in list)
		{
			PlayFile(item);
		}
	}
	private void SeekRelative(object? secondsParam)
	{
		double result;
		if (secondsParam is double seconds)
		{
			_playback.SeekRelative(seconds);
		}
		else if (secondsParam != null && double.TryParse(secondsParam.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out result))
		{
			_playback.SeekRelative(result);
		}
	}
	private void SetSpeedPreset(string speedStr)
	{
		if (float.TryParse(speedStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
		{
			Speed = result;
		}
	}
	private void ResetSpeedPitch()
	{
		Speed = 1f;
		Pitch = 0f;
	}
	private void ToggleSoundEffect(object? param)
	{
		if (param != null && int.TryParse(param.ToString(), out var result))
		{
			CurrentSoundEffect = ((CurrentSoundEffect == result) ? (-1) : result);
		}
	}
	private void SelectEqPreset(EqPreset? preset)
	{
		if (preset != null)
		{
			CurrentEqPreset = preset;
			Band0 = preset.BandGains[0];
			Band1 = preset.BandGains[1];
			Band2 = preset.BandGains[2];
			Band3 = preset.BandGains[3];
			Band4 = preset.BandGains[4];
			Band5 = preset.BandGains[5];
			Band6 = preset.BandGains[6];
			Band7 = preset.BandGains[7];
			Band8 = preset.BandGains[8];
			Band9 = preset.BandGains[9];
			_playback.Engine.SetAllBands(preset.BandGains);
			_settings.EqualizerPreset = preset.Name;
		}
	}
	private void ToggleShuffle()
	{
		_playback.ToggleShuffle();
		ShuffleEnabled = _playback.Engine.ShuffleEnabled;
	}
	private void ToggleRepeat()
	{
		_playback.ToggleRepeat();
		PlayMode = _playback.Engine.PlayMode;
	}
	private void ToggleFavorite()
	{
		if (CurrentTrack != null)
		{
			_db.ToggleFavorite(CurrentTrack.Id);
			CurrentTrack.IsFavorite = !CurrentTrack.IsFavorite;
			IsFavorite = CurrentTrack.IsFavorite;
			ShowStatusBar(CurrentTrack.IsFavorite ? "Added to Favorites" : "Removed from Favorites", 2400);
			UpdateHomeCardCounts();
			if (CurrentView == "favorites")
			{
				LoadFavoriteTracks();
			}
		}
	}

	public void ToggleFavoriteForTrack(MusicTrack? track)
	{
		if (track != null)
		{
			_db.ToggleFavorite(track.Id);
			track.IsFavorite = !track.IsFavorite;
			ShowStatusBar(track.IsFavorite ? "Added to Favorites" : "Removed from Favorites", 2400);
			UpdateHomeCardCounts();
			if (CurrentView == "favorites")
			{
				LoadFavoriteTracks();
			}
		}
	}
	private async Task ShuffleAllAsync()
	{
		List<MusicTrack> list = await Task.Run(() => _db.GetAllTracks());
		if (list.Count != 0)
		{
			Random rng = new Random();
			List<MusicTrack> list2 = list.OrderBy((MusicTrack _) => rng.Next()).ToList();
			_playback.PlayList(list2);
			CurrentTrack = list2[0];
			IsPlaying = true;
			ShuffleEnabled = true;
			_playback.Engine.ShuffleEnabled = true;
		}
	}
	private void ToggleSelectMode()
	{
		IsSelectMode = !IsSelectMode;
	}
	private void PlayTrack(MusicTrack? track)
	{
		MusicTrack track2 = track;
		if (track2 != null && track2.IsHidden) return; // hidden items never play (shown dimmed in Folders only)
		if (track2 != null)
		{
			int currentManagedThreadId = Environment.CurrentManagedThreadId;
			LogHelper.LogInfo($"[PLAYBACK] UI Thread={currentManagedThreadId}: Click track '{track2.Title}' (Id={track2.Id})");
			long num = UtilSecondTimestamp();
			List<MusicTrack> list = GetContextTracks();
			if (list.Count == 0 || !list.Any((MusicTrack t) => t.Id == track2.Id))
			{
				list = ((Tracks.Count > 0) ? Tracks.ToList() : new List<MusicTrack> { track2 });
			}
			long num2 = UtilSecondTimestamp();
			int num3 = list.FindIndex((MusicTrack t) => t.Id == track2.Id);
			long num4 = UtilSecondTimestamp();
			_playback.PlayList(list, (num3 >= 0) ? num3 : 0);
			long num5 = UtilSecondTimestamp();
			CurrentTrack = track2;
			IsPlaying = true;
			LoadLyrics(track2);
			long num6 = UtilSecondTimestamp();
			LogHelper.LogInfo($"[PLAYBACK] UI Thread={currentManagedThreadId}: PlayTrack synchronous took {num6 - num}ms (context={num2 - num}ms find={num4 - num2}ms playList={num5 - num4}ms ui/meta={num6 - num5}ms)");
		}
	}

	private static long UtilSecondTimestamp()
	{
		return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
	}
	private void OnHomeCardClick(HomeCard? card)
	{
		if (card != null)
		{
			Navigate(card.TargetView);
		}
	}

	private string? ResolveFolderDisplayName(string? folderPath)
	{
		if (string.IsNullOrWhiteSpace(folderPath)) return null;
		string? displayName = Folders.FirstOrDefault(f => string.Equals(f.Path, folderPath, StringComparison.OrdinalIgnoreCase))?.Name;
		if (!string.IsNullOrWhiteSpace(displayName)) return displayName;
		string trimmed = folderPath.TrimEnd('\\', '/');
		string? fileName = Path.GetFileName(trimmed);
		return !string.IsNullOrEmpty(fileName) ? fileName : trimmed;
	}

	/// <summary>Synchronously resets the explorer surface for a new folder
	/// before the view becomes visible, so a stale deep breadcrumb (or stale
	/// rows) can never flash for a frame while the async load is in flight.
	/// Breadcrumbs are rebuilt from the already-loaded managed folders.</summary>
	private void ResetFolderNavigationSynchronously(string folderPath)
	{
		// Same single-swap discipline as the publish: no per-change unified
		// rebuilds while the stale collections are cleared (the explicit
		// unified clear below plus one final refresh settle the frame).
		_suppressFolderDetailUnifiedRefresh = true;
		FolderDetailTracks.ReplaceAll(new List<MusicTrack>());
		FolderDetailSubfolders.Clear();
		FolderDetailVisibleSubfolders.Clear();
		FolderDetailUnifiedRows.ReplaceAll(new List<object>());

		var crumbs = new List<FolderCrumb> { new("Added Folders", null, false) };
		string full;
		try { full = Path.GetFullPath(folderPath).TrimEnd('\\', '/'); }
		catch { full = folderPath.Trim().TrimEnd('\\', '/'); }

		var rootFolder = Folders
			.Where(f => !string.IsNullOrEmpty(f.Path))
			.OrderByDescending(f => f.Path.TrimEnd('\\', '/').Length)
			.FirstOrDefault(f =>
			{
				string root = f.Path.TrimEnd('\\', '/');
				return full.Equals(root, StringComparison.OrdinalIgnoreCase)
					|| full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
			});

		if (rootFolder is not null)
		{
			string root = rootFolder.Path.TrimEnd('\\', '/');
			string rootName = !string.IsNullOrWhiteSpace(rootFolder.Name) ? rootFolder.Name : Path.GetFileName(root);
			crumbs.Add(new FolderCrumb(string.IsNullOrEmpty(rootName) ? root : rootName, root, true));
			if (!string.Equals(root, full, StringComparison.OrdinalIgnoreCase))
			{
				string accum = root;
				string relative = Path.GetRelativePath(root, full);
				if (relative != ".")
				{
					foreach (string part in relative.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
					{
						accum = Path.Combine(accum, part);
						crumbs.Add(new FolderCrumb(part, accum, true));
					}
				}
			}
		}
		else
		{
			string name = Path.GetFileName(full);
			crumbs.Add(new FolderCrumb(string.IsNullOrEmpty(name) ? full : name, full, true));
		}

		crumbs[^1] = crumbs[^1] with { IsCurrent = true };
		FolderBreadcrumbs.Clear();
		foreach (var crumb in crumbs) FolderBreadcrumbs.Add(crumb);
		_suppressFolderDetailUnifiedRefresh = false;
		RefreshFolderDetailUnifiedRows();
	}

	public void NavigateToFolder(string folderPath)
	{
		// Inside any folder below Added Folders, + Add Folder stays frozen.
		CanAddFolderAtCurrentLevel = false;
		_pendingAllSongsFolderPath = null; // standalone entry cancels any pending in-tab drill
		ResetFolderNavigationSynchronously(folderPath);
		var token = BeginNavigationToken();
		if (MusicPlayer.Diagnostics.NavigationProbe.Current == null)
			MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation(CurrentView, "folder_detail", "Enter");
		MusicPlayer.Diagnostics.NavigationProbe.RecordHandlerStarted();
		// Publish the title synchronously BEFORE switching views: the async
		// load used to set it only after the DB query (and without notifying
		// CurrentTrackListTitle), leaving the header blank on first visit.
		string? displayName = ResolveFolderDisplayName(folderPath);
		if (!string.IsNullOrEmpty(displayName))
			CurrentFolderName = displayName;
		// Never record a consecutive duplicate: popping back to the view we are
		// already on notifies nothing (silent no-op GoBack) and strands later
		// backs — the ghost empty page. Mirrors Navigate().
		if (!string.Equals(CurrentView, "folder_detail", StringComparison.OrdinalIgnoreCase))
			_viewHistory.Push(CurrentView);
		CurrentView = "folder_detail";
		MusicPlayer.Diagnostics.NavigationProbe.RecordViewModelStateUpdated();
		LoadFolderDetail(folderPath, token);
		OnPropertyChanged("CanNavigateBack");
	}

	public void NavigateToArtist(string artistName)
	{
		string prev = CurrentView;
		// See NavigateToFolder: no consecutive duplicates in history.
		if (!string.Equals(CurrentView, "artist_detail", StringComparison.OrdinalIgnoreCase))
			_viewHistory.Push(CurrentView);
		CurrentView = "artist_detail";
		LogHelper.LogInfo($"NavigateToArtist: '{artistName}' prevView='{prev}' newView='{CurrentView}'");
		LoadArtistDetail(artistName);
		OnPropertyChanged("CanNavigateBack");
	}

	public void NavigateToGenre(string genre)
	{
		// See NavigateToFolder: no consecutive duplicates in history.
		if (!string.Equals(CurrentView, "genre_detail", StringComparison.OrdinalIgnoreCase))
			_viewHistory.Push(CurrentView);
		CurrentView = "genre_detail";
		LoadGenreDetail(genre);
		OnPropertyChanged("CanNavigateBack");
	}

	public void NavigateToAlbum(string albumName, string artistName, MusicTrack? artSource = null)
	{
		// See NavigateToFolder: no consecutive duplicates in history.
		if (!string.Equals(CurrentView, "album_detail", StringComparison.OrdinalIgnoreCase))
			_viewHistory.Push(CurrentView);
		CurrentView = "album_detail";
		LoadAlbumDetail(albumName, artistName, artSource);
		OnPropertyChanged("CanNavigateBack");
	}
	private void Navigate(string page)
	{
		// The full-page Playlists view was removed: every legacy "playlists"
		// navigation (sidebar, MiniPlayer, menus) now opens the floating
		// Playlists overlay instead, without touching the back stack.
		if (string.Equals(page, "playlists", StringComparison.OrdinalIgnoreCase))
		{
			ShowPlaylistsOverlay = true;
			LoadPlaylists();
			return;
		}
		// Clicking the already-active sidebar page must not reload or replay
		// its entrance animation. "songs" also checks the tab, so clicking
		// All Songs while on Artists still switches tabs.
		bool alreadyOnTarget = page == "songs"
			? CurrentView == "songs" && string.Equals(_currentTab, "songs", StringComparison.OrdinalIgnoreCase)
			: string.Equals(CurrentView, page, StringComparison.OrdinalIgnoreCase);
		if (alreadyOnTarget) return;
		MusicPlayer.Views.SmoothScrollHelper.MarkInteraction();
		var token = BeginNavigationToken();
		if (MusicPlayer.Diagnostics.NavigationProbe.Current == null)
			MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation(CurrentView, page, "Enter");
		MusicPlayer.Diagnostics.NavigationProbe.RecordHandlerStarted();
		// Moving between folder surfaces (Added Folders ↔ a subfolder) is a
		// hierarchy step, not a page navigation: never push it onto the
		// page-back stack (the breadcrumb up-arrow handles folder levels).
		if (!string.Equals(CurrentView, page, StringComparison.OrdinalIgnoreCase)
			&& !(IsFolderView(CurrentView) && IsFolderView(page)))
		{
			_viewHistory.Push(CurrentView);
		}
		CurrentView = page;
		MusicPlayer.Diagnostics.NavigationProbe.RecordViewModelStateUpdated();
		ShowSettings = page == "settings";
		switch (page)
		{
		case "favorites":
			if (!IsInitializing && FavoriteTracks.Count == 0)
			{
				LoadFavoriteTracks(token);
			}
			break;
		case "recent":
			if (!IsInitializing && RecentPlayTracks.Count == 0)
			{
				LoadRecentPlayTracks(token);
			}
			break;
		case "recent_add":
			if (!IsInitializing && RecentAddTracks.Count == 0)
			{
				LoadRecentAddTracks(token);
			}
			break;
		case "most_played":
			if (!IsInitializing && MostPlayedTracks.Count == 0)
			{
				LoadMostPlayedTracks(token);
			}
			break;
		case "albums":
			if (Albums.Count == 0)
			{
				LoadAlbums();
			}
			break;
		case "artists":
			if (Artists.Count == 0)
			{
				LoadArtists();
			}
			break;
		case "genres":
			if (Genres.Count == 0)
			{
				LoadGenres();
			}
			break;
		case "folders":
			if (Folders.Count == 0)
			{
				LoadFolders(token);
			}
			break;
		case "songs":
			if (!IsInitializing && Tracks.Count == 0)
			{
				LoadLibrary();
			}
			break;
		case "theme":
			LoadWallpapers();
			break;
		}
		OnPropertyChanged("CanNavigateBack");
	}
	private void ShowEqualizerPanel()
	{
		IsDrawerOpen = false;
		ShowEqualizer = !ShowEqualizer;
	}
	private void ShowSoundEffectsPanel()
	{
		IsDrawerOpen = false;
		ShowSoundEffects = !ShowSoundEffects;
	}
	private void ShowLyricsPanel()
	{
		ShowLyrics = !ShowLyrics;
	}
	private void ShowSettingsPanel()
	{
		Navigate("settings");
	}
	private void ShowQueuePanel()
	{
		ShowQueue = !ShowQueue;
	}
	private void SwitchArtistDetailTab(string tab)
	{
		ArtistDetailActiveTab = tab;
	}
	private void PlayArtist()
	{
		if (ArtistDetailTracks.Count != 0)
		{
			PlayTrackCommand.Execute(ArtistDetailTracks[0]);
		}
	}
	private void ShuffleArtist()
	{
		PlayShuffled(ArtistDetailTracks);
	}
	private void AddArtistToQueue()
	{
		EnqueueTracks(ArtistDetailTracks);
	}
	private void PlayAlbum()
	{
		if (AlbumDetailTracks.Count != 0)
		{
			PlayTrackCommand.Execute(AlbumDetailTracks[0]);
		}
	}
	private void ShuffleAlbum()
	{
		PlayShuffled(AlbumDetailTracks);
	}
	private void AddAlbumToQueue()
	{
		EnqueueTracks(AlbumDetailTracks);
	}
	private void PlayPlaylistDetail()
	{
		if (PlaylistDetailTracks.Count != 0)
		{
			PlayTrackCommand.Execute(PlaylistDetailTracks[0]);
		}
	}
	private void ShufflePlaylistDetail()
	{
		PlayShuffled(PlaylistDetailTracks);
	}

	private void PlayGenreDetail()
	{
		if (GenreDetailTracks.Count != 0)
		{
			PlayTrackCommand.Execute(GenreDetailTracks[0]);
		}
	}

	private void ShuffleGenreDetail()
	{
		PlayShuffled(GenreDetailTracks);
	}

	private void AddPlaylistDetailToQueue()
	{
		EnqueueTracks(PlaylistDetailTracks);
	}
	private void RemoveTrackFromPlaylist(MusicTrack? track)
	{
		if (track == null || CurrentPlaylistId <= 0) return;
		_db.RemoveTrackFromPlaylist(CurrentPlaylistId, track.Id);
		PlaylistDetailTracks.Remove(track);
		PlaylistDetailTrackCount = PlaylistDetailTracks.Count;
		OnPropertyChanged("PlaylistDetailTrackCount");
		RefreshPlaylistDetailMeta();
		LoadPlaylists();
		ShowStatusBar($"Removed '{track.Title}' from playlist");
	}

	public Task<List<MusicTrack>> GetPlaylistDetailAddableTracksAsync()
	{
		int playlistId = CurrentPlaylistId;
		var existingIds = PlaylistDetailTracks.Select(track => track.Id).ToHashSet();
		return Task.Run(() =>
		{
			if (playlistId <= 0) return new List<MusicTrack>();
			return _db.GetAllTracks()
				.Where(track => !existingIds.Contains(track.Id))
				.OrderBy(track => track.Title, StringComparer.CurrentCultureIgnoreCase)
				.ToList();
		});
	}

	public int AddTracksToCurrentPlaylist(IEnumerable<MusicTrack> tracks)
	{
		if (CurrentPlaylistId <= 0) return 0;

		var existingTracks = _db.GetPlaylistTracks(CurrentPlaylistId);
		var existingIds = existingTracks.Select(track => track.Id).ToHashSet();
		int position = existingTracks.Count;
		int added = 0;
		foreach (var track in tracks)
		{
			if (track == null || !existingIds.Add(track.Id)) continue;
			_db.AddTrackToPlaylist(CurrentPlaylistId, track.Id, position);
			track.TrackNumber = position + 1;
			PlaylistDetailTracks.Add(track);
			position++;
			added++;
		}

		if (added == 0) return 0;
		PlaylistDetailTrackCount = PlaylistDetailTracks.Count;
		OnPropertyChanged("PlaylistDetailTrackCount");
		RefreshPlaylistDetailMeta();
		LoadPlaylists();
		ShowStatusBar($"Added {added} song{(added == 1 ? "" : "s")} to '{CurrentPlaylistName}'");
		return added;
	}

	private async Task AddManagedFolderAsync()
	{
		OpenFolderDialog openFolderDialog = new OpenFolderDialog
		{
			Title = "Select Music Folder"
		};
		if (!openFolderDialog.ShowDialog().GetValueOrDefault())
		{
			return;
		}
		string folderPath = openFolderDialog.FolderName;
		string text = Path.GetFileName(folderPath);
		if (string.IsNullOrEmpty(text))
		{
			text = folderPath;
		}
		if (_db.GetManagedFolder(folderPath) != null)
		{
			MessageBox.Show("This folder is already added.", "Folder Exists", MessageBoxButton.OK, MessageBoxImage.Asterisk);
			return;
		}
		ManagedMusicFolder folder = new ManagedMusicFolder
		{
			Path = folderPath,
			Name = text,
			Enabled = true,
			AddedDate = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
			LastScanDate = 0L
		};
		_db.AddManagedFolder(folder);
		ShowStatusBarLoading($"Scanning folder: {text}...");
		try
		{
			await _scanner.ScanFolderAsync(folderPath);
			ManagedMusicFolder managedFolder = _db.GetManagedFolder(folderPath);
			if (managedFolder != null)
			{
				_db.UpdateManagedFolderLastScan(managedFolder.Id);
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to scan folder: {Folder}", folderPath);
			ShowStatusBarLoading("Scan failed");
			MessageBox.Show("Failed to scan folder:\n" + ex.Message, "Scan Error", MessageBoxButton.OK, MessageBoxImage.Hand);
		}
		LoadLibraryFull();
		ShowStatusBar("Done", 1500);
		UpdateHomeCardCounts();
	}
	private async Task RemoveManagedFolder(FolderItem? folder)
	{
		FolderItem folder2 = folder;
		if (folder2 == null || !folder2.IsManaged || MessageBox.Show("Remove \"" + folder2.Name + "\" from library?\n\nFiles will NOT be deleted from disk.", "Remove Folder", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
		{
			return;
		}

		InvalidateManagedTracksSnapshot();
		List<MusicTrack> tracksBeforeRemoval = await GetManagedTracksSnapshotAsync();
		List<MusicTrack> removedTracks = new List<MusicTrack>();
		try
		{
			removedTracks = await Task.Run(() => _db.RemoveManagedFolderAndCleanTracks(folder2.Id));
		}
		catch (Exception exception)
		{
			_logger.LogError(exception, "Failed to remove managed folder: {Folder}", folder2.Name);
			ShowStatusBar("Failed to remove folder from the library", 3500);
			return;
		}

		InvalidateManagedTracksSnapshot();
		List<MusicTrack> activeTracks = await GetManagedTracksSnapshotAsync();
		HashSet<string> activePaths = BuildActiveTrackPathSet(activeTracks);
		HashSet<int> activeTrackIds = activeTracks.Select(track => track.Id).ToHashSet();
		HashSet<int> removedTrackIds = FindRemovedTrackIds(tracksBeforeRemoval, activePaths, activeTrackIds);
		removedTrackIds.UnionWith(removedTracks.Select(track => track.Id));

		await DispatchAsync(() => PurgeInactiveTrackReferences(activePaths, removedTrackIds));
		RefreshTrackSurfacesAfterLibraryChange();
	}

	/// <summary>One shared refresh for every track-backed surface after the
	/// library changes: tabs, Favorites/Recent Play/Recent Add/Most Play (they
	/// are not part of LoadLibraryFull) and the Home counters.</summary>
	public void RefreshTrackSurfacesAfterLibraryChange()
	{
		LoadLibraryFull();
		LoadFavoriteTracks();
		LoadRecentPlayTracks();
		LoadRecentAddTracks();
		LoadMostPlayedTracks();
		UpdateHomeCardCounts();
		// Folder empty states and the playlist area react immediately.
		OnPropertyChanged("HasNoMusic");
		OnPropertyChanged("HasNoSearchResults");
	}
	private void NavigateToPlaylists()
	{
		ShowPlaylistsOverlay = true;
		LoadPlaylists();
	}
	private void ToggleSearch()
	{
		IsSearching = !IsSearching;
	}
	private void ToggleMute()
	{
		if (Volume > 0.5f)
		{
			_previousVolumeBeforeMute = Volume;
			Volume = 0;
		}
		else
		{
			Volume = _previousVolumeBeforeMute > 0.5f ? _previousVolumeBeforeMute : 80f;
		}
	}
	private void Search()
	{
		ObservableCollection<MusicTrack> currentViewSource = GetCurrentViewSource();
		if (string.IsNullOrWhiteSpace(SearchQuery))
		{
			SearchResults.Clear();
			OnPropertyChanged("DisplayedTracks");
			NotifyAllDedicatedDisplayedTracks();
			OnPropertyChanged("HasNoMusic");
			return;
		}
		string q = SearchQuery.Trim();
		List<MusicTrack> items = currentViewSource.Where((MusicTrack t) => (!string.IsNullOrEmpty(t.Title) && t.Title.Contains(q, StringComparison.OrdinalIgnoreCase)) || (!string.IsNullOrEmpty(t.Artist) && t.Artist.Contains(q, StringComparison.OrdinalIgnoreCase)) || (!string.IsNullOrEmpty(t.Album) && t.Album.Contains(q, StringComparison.OrdinalIgnoreCase)) || (!string.IsNullOrEmpty(t.Genre) && t.Genre.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
		SearchResults.ReplaceAll(items);
		OnPropertyChanged("DisplayedTracks");
		NotifyAllDedicatedDisplayedTracks();
		OnPropertyChanged("HasNoMusic");
	}
	private void PlayPlaylist(PlaylistViewModel? playlist)
	{
		if (playlist != null)
		{
			List<MusicTrack> playlistTracks = _db.GetPlaylistTracks(playlist.Id);
			if (playlistTracks.Count > 0)
			{
				_playback.PlayList(playlistTracks);
				CurrentTrack = playlistTracks[0];
				IsPlaying = true;
			}
		}
	}
	private void CreatePlaylist(string? name)
	{
		if (!string.IsNullOrWhiteSpace(name))
		{
			string normalizedName = name.Trim();
			if (_db.GetAllPlaylists().Any(playlist =>
				string.Equals(playlist.Name.Trim(), normalizedName, StringComparison.OrdinalIgnoreCase)))
			{
				ShowStatusBar("Playlist name already exists");
				return;
			}

			_db.InsertPlaylist(new Playlist
			{
				Name = normalizedName,
				DateCreated = DateTime.Now.ToBinary(),
				DateModified = DateTime.Now.ToBinary()
			});
			LoadPlaylists();
			ShowStatusBar("Playlist created", 2400);
		}
	}

	public List<Playlist> GetPlaylistNameValidationSnapshot() => _db.GetAllPlaylists();
	private void AddToQueue(MusicTrack? track)
	{
		if (track != null)
		{
			_playback.Engine.AddToQueue(track);
			RefreshQueue();
			SaveQueueState();
		}
	}
	private void EnqueueTracks(IEnumerable<MusicTrack> tracks)
	{
		bool added = false;
		foreach (MusicTrack t in tracks)
		{
			if (_playback.Engine.Queue.Any((MusicTrack q) => q.Id == t.Id))
			{
				continue;
			}
			_playback.Engine.AddToQueue(t);
			added = true;
		}
		if (added)
		{
			RefreshQueue();
			SaveQueueState();
		}
	}
	private void PlayShuffled(IReadOnlyCollection<MusicTrack> tracks)
	{
		if (tracks.Count == 0) return;
		List<MusicTrack> items = tracks.OrderBy((MusicTrack _) => Guid.NewGuid()).ToList();
		Queue.ReplaceAll(items);
		_playback.Engine.SetQueue(items, 0);
		_playback.Engine.LoadAndPlayAsync(items[0]);
		CurrentTrack = items[0];
		IsPlaying = true;
		LoadLyrics(items[0]);
		SaveQueueState();
	}
	private void RemoveFromQueue(MusicTrack? track)
	{
		MusicTrack track2 = track;
		if (track2 == null) return;
		bool isPlaying = CurrentTrack != null && CurrentTrack.Id == track2.Id;
		int num = _playback.Engine.Queue.ToList().FindIndex((MusicTrack t) => t.Id == track2.Id);
		if (num < 0) return;
		_playback.Engine.RemoveFromQueue(num);
		RefreshQueue();
		SaveQueueState();
		if (!isPlaying) return;
		if (_playback.Engine.Queue.Count > 0)
		{
			int nextIdx = Math.Max(0, Math.Min(_playback.Engine.CurrentIndex, _playback.Engine.Queue.Count - 1));
			MusicTrack next = _playback.Engine.Queue[nextIdx];
			_playback.Engine.LoadAndPlayAsync(next);
			CurrentTrack = next;
			IsPlaying = true;
			LoadLyrics(next);
			RefreshQueue();
		}
		else
		{
			_playback.Engine.Stop();
			CurrentTrack = null;
			IsPlaying = false;
		}
	}

	// Moves a queue row (drag & drop / move buttons) keeping the engine (single
	// source of truth) and the UI collection in lock-step. When saveState is
	// false (live drag), no DB write happens — callers save once on drop.
	public void MoveQueueItem(int oldIndex, int newIndex, bool saveState = true)
	{
		if (oldIndex == newIndex) return;
		if (oldIndex < 0 || newIndex < 0) return;
		if (oldIndex >= Queue.Count || newIndex >= Queue.Count) return;
		if (_playback.Engine.MoveQueueItem(oldIndex, newIndex))
		{
			Queue.Move(oldIndex, newIndex);
			if (saveState) SaveQueueState();
		}
	}

	public void FinalizeQueueDrag()
	{
		SaveQueueState();
	}
	private void ClearQueue()
	{
		_playback.Engine.ClearQueue();
		RefreshQueue();
		SaveQueueState();
	}
	private void ClearUpcomingQueue()
	{
		if (CurrentTrack != null)
		{
			var current = CurrentTrack;
			_playback.Engine.SetQueue(new List<MusicTrack> { current }, 0);
			RefreshQueue();
			SaveQueueState();
		}
		else
		{
			ClearQueue();
		}
	}
	private void MoveQueueUp(MusicTrack? track)
	{
		if (track == null) return;
		int num = Queue.IndexOf(track);
		if (num > 0) MoveQueueItem(num, num - 1);
	}
	private void MoveQueueDown(MusicTrack? track)
	{
		if (track == null) return;
		int num = Queue.IndexOf(track);
		if (num >= 0 && num < Queue.Count - 1) MoveQueueItem(num, num + 1);
	}
	private void PlayQueueTrack(MusicTrack? track)
	{
		if (track != null)
		{
			int num = Queue.IndexOf(track);
			if (num >= 0)
			{
				_playback.Engine.SetQueue(Queue.ToList(), num);
				_playback.Engine.LoadAndPlayAsync(track);
				CurrentTrack = track;
				IsPlaying = true;
				LoadLyrics(track);
				SaveQueueState();
			}
		}
	}
	private void SaveQueueAsPlaylist()
	{
		if (Queue.Count == 0)
		{
			return;
		}
		NewPlaylistDialog newPlaylistDialog = new NewPlaylistDialog($"Queue {DateTime.Now:MM-dd HH:mm}", "Save Queue as Playlist", "Save")
		{
			Owner = Application.Current.MainWindow
		};
		if (newPlaylistDialog.ShowDialog().GetValueOrDefault())
		{
			Playlist pl = new Playlist
			{
				Name = newPlaylistDialog.PlaylistName,
				DateCreated = DateTime.Now.ToBinary(),
				DateModified = DateTime.Now.ToBinary(),
				SortOrder = Playlists.Count
			};
			_db.InsertPlaylist(pl);
			int playlistId = _db.GetAllPlaylists().FirstOrDefault((Playlist p) => p.Name == pl.Name)?.Id ?? pl.Id;
			for (int i = 0; i < Queue.Count; i++)
			{
				_db.AddTrackToPlaylist(playlistId, Queue[i].Id, i);
			}
			LoadPlaylists();
			MessageBox.Show($"Saved {Queue.Count} tracks to '{newPlaylistDialog.PlaylistName}'", "Queue");
		}
	}

	public void SyncEngineQueue() { SyncEngineQueueInternal(); }

	private void SyncEngineQueueInternal()
	{
		MusicTrack current = _playback.Engine.CurrentTrack;
		List<MusicTrack> tracks = Queue.ToList();
		int index = (current != null) ? tracks.FindIndex((MusicTrack t) => t.Id == current.Id) : _playback.Engine.CurrentIndex;
		if (index < 0) index = _playback.Engine.CurrentIndex;
		_playback.Engine.SetQueue(tracks, index);
		SaveQueueState();
	}

	private void SaveQueueState()
	{
		List<QueueItem> items = Queue.Select((MusicTrack t, int i) => new QueueItem
		{
			TrackId = t.Id,
			Position = i
		}).ToList();
		_db.SaveQueue(items);
	}

	private void RestoreQueueOnStartup()
	{
		try
		{
			List<MusicTrack> saved = _db.GetQueue();
			if (saved.Count == 0)
			{
				_playback.Engine.ClearQueue();
				Queue.Clear();
			}
			else
			{
				_playback.Engine.SetQueue(saved, -1);
				Queue.ReplaceAll(saved);
				LogHelper.LogInfo($"[Queue] Restored {saved.Count} tracks from database");
			}
			SaveQueueState();
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to restore and sanitize the playback queue");
		}
	}

	private void RefreshQueue()
	{
		IReadOnlyList<MusicTrack> queue = _playback.Engine.Queue;
		if (Queue.Count != queue.Count || !SameTrackOrder(Queue, queue))
		{
			Queue.ReplaceAll(queue);
		}
		UpdateQueueSummary();
		ApplyQueueFilter();
	}

	private static bool SameTrackOrder(IReadOnlyList<MusicTrack> a, IReadOnlyList<MusicTrack> b)
	{
		if (a.Count != b.Count)
		{
			return false;
		}
		for (int i = 0; i < a.Count; i++)
		{
			MusicTrack musicTrack = a[i];
			MusicTrack musicTrack2 = b[i];
			if (musicTrack != musicTrack2 && musicTrack.Id != musicTrack2.Id)
			{
				return false;
			}
		}
		return true;
	}

	public double GetWindowSetting(string key, double defaultValue)
	{
		if (!double.TryParse(_db.GetSetting(key, string.Empty), out var result))
		{
			return defaultValue;
		}
		return result;
	}

	public bool GetWindowSettingBool(string key, bool defaultValue)
	{
		return _db.GetSettingBool(key, defaultValue);
	}

	public void SetWindowSetting(string key, double value)
	{
		_db.SetSetting(key, value.ToString("R"));
	}

	public void SetWindowSetting(string key, bool value)
	{
		_db.SetSetting(key, value.ToString());
	}

	private void LoadSettings()
	{
		_settings.LoadAll();
		_settings.SettingsChanged += OnSettingsChanged;
		LoadSortDirections();
		LibrarySortOrder = _settings.LibraryOrder ?? string.Empty;
		IsLibrarySortDescending = ResolveStoredSortDirection();
		Volume = _settings.Volume * 100f;
		Balance = _settings.Balance;
		Speed = _settings.Speed;
		Pitch = _settings.Pitch;
		ShuffleEnabled = _settings.Shuffle;
		PlayMode = (PlayMode)_settings.RepeatMode;
		EqEnabled = _settings.EqualizerEnabled;
		BassBoostEnabled = _settings.BassBoostEnabled;
		BassBoostStrength = _settings.BassBoostStrength;
		VirtualizerEnabled = _settings.VirtualizerEnabled;
		VirtualizerStrength = _settings.VirtualizerStrength;
		_isApplyingEqPreset = true;
		try
		{
			string presetName = _db.GetSetting("pref_eq_preset", "Normal");
			var preset = EqPresets.FirstOrDefault((EqPreset p) => p.Name == presetName) ?? EqPresets.FirstOrDefault((EqPreset p) => p.Name == "Normal") ?? EqPresets[0];
			_currentEqPreset = preset;
			OnPropertyChanged(nameof(CurrentEqPreset));

			float[] initialGains = new float[10];
			if (preset.Name == "Custom")
			{
				for (int i = 0; i < 10; i++)
				{
					var s = _db.GetSetting($"pref_eq_band_{i}", "0");
					if (float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
					{
						initialGains[i] = Math.Clamp(v, -15f, 15f);
					}
				}
			}
			else
			{
				Array.Copy(preset.BandGains, initialGains, 10);
			}

			ApplyBandsInternal(initialGains);
		}
		finally
		{
			_isApplyingEqPreset = false;
		}
		CurrentSoundEffect = _settings.SoundEffect;
		ReverbPreset = (ReverbPreset)_db.GetSettingInt("pref_reverb_preset");
		ReverbEnabled = _db.GetSettingBool("pref_reverb_enabled");
		LoudnessEnabled = _db.GetSettingBool("pref_loudness_enabled");
		LoudnessGain = _db.GetSettingFloat("pref_loudness_gain", 6f);
		PreampDb = _db.GetSettingFloat("pref_eq_preamp", 0f);
		_playback.Engine.Volume = Volume / 100f;
		_playback.Engine.Balance = Balance;
		_playback.Engine.Speed = Speed;
		_playback.Engine.Pitch = Pitch;
		_playback.Engine.ShuffleEnabled = ShuffleEnabled;
		_playback.Engine.PlayMode = PlayMode;
		_playback.Engine.EqualizerEnabled = EqEnabled;
		_playback.Engine.BassBoostEnabled = BassBoostEnabled;
		_playback.Engine.BassBoostStrength = BassBoostStrength;
		_playback.Engine.VirtualizerEnabled = VirtualizerEnabled;
		_playback.Engine.VirtualizerStrength = VirtualizerStrength;
		_playback.Engine.ReverbPreset = ReverbPreset;
		_playback.Engine.ReverbEnabled = ReverbEnabled;
		_playback.Engine.LoudnessEnabled = LoudnessEnabled;
		_playback.Engine.LoudnessGain = LoudnessGain;
		_playback.Engine.PreampDb = PreampDb;
		_playback.Engine.ActiveSoundEffect = (SoundEffectType)CurrentSoundEffect;
		if (_settings.OutputDevice >= 0)
		{
			_playback.Engine.DeviceNumber = _settings.OutputDevice;
		}
		string savedWp = _db.GetSetting("app_wallpaper", "");
		// Resolve old-style paths (file paths, pack URIs, Assets paths) to current format.
		var resolvedEntry = WallpaperCatalog.Resolve(savedWp);
		if (resolvedEntry != null)
		{
			BackgroundImagePath = resolvedEntry.ResourceUri;
		}
		else if (!string.IsNullOrEmpty(savedWp) && (savedWp.StartsWith("pack:") || System.IO.File.Exists(savedWp)))
		{
			BackgroundImagePath = savedWp;
		}
		else if (!string.IsNullOrEmpty(savedWp))
		{
			// Unresolvable: fall back to default
			var defaultEntry = WallpaperCatalog.FindById(WallpaperCatalog.DefaultId);
			if (defaultEntry != null)
			{
				BackgroundImagePath = defaultEntry.ResourceUri;
				_db.SetSetting("app_wallpaper", defaultEntry.Id);
			}
		}
		string savedBlur = _db.GetSetting("app_wallpaper_blur", "0");
		if (double.TryParse(savedBlur, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double bVal))
		{
			WallpaperBlur = Math.Clamp(bVal, 0.0, 50.0);
		}
		string savedAlpha = _db.GetSetting("app_wallpaper_alpha", "51");
		if (double.TryParse(savedAlpha, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double aVal))
		{
			WallpaperAlpha = Math.Clamp(aVal, 0.0, 255.0);
		}
		ApplySettingEffects();
	}

	private void OnSettingsChanged(string propertyName)
	{
		if (propertyName == null)
		{
			return;
		}
		switch (propertyName.Length)
		{
		case 17:
			switch (propertyName[4])
			{
			default:
				return;
			case 'H':
				if (!(propertyName == "ShowHiddenFolders"))
				{
					return;
				}
				break;
			case 'r':
				if (!(propertyName == "IgnoreShortTracks"))
				{
					return;
				}
				break;
			case 'S':
				if (propertyName == "ShowShuffleButton")
				{
					OnPropertyChanged("IsShuffleButtonVisible");
				}
				return;
			case 's':
				if (propertyName == "CrossfadeDuration")
				{
					_playback.Engine.CrossfadeDuration = _settings.CrossfadeDuration;
				}
				return;
			case 'D':
				if (propertyName == "ShowDesktopLyrics")
				{
					OnPropertyChanged("IsDesktopLyricsVisible");
				}
				return;
			}
			goto IL_01fe;
		case 15:
			switch (propertyName[0])
			{
			default:
				return;
			case 'S':
				break;
			case 'G':
				if (propertyName == "GaplessPlayback")
				{
					_playback.Engine.GaplessPlayback = _settings.GaplessPlayback;
				}
				return;
			}
			if (!(propertyName == "ShowDirectories"))
			{
				break;
			}
			goto IL_01fe;
		case 13:
			switch (propertyName[0])
			{
			default:
				return;
			case 'E':
				break;
			case 'C':
				if (propertyName == "ClickAddQueue")
				{
					OnPropertyChanged("ClickAddQueueEnabled");
				}
				return;
			}
			if (!(propertyName == "ExcludeBySize"))
			{
				break;
			}
			goto IL_01fe;
		case 19:
			switch (propertyName[0])
			{
			case 'S':
				if (propertyName == "ShowForwardBackward")
				{
					OnPropertyChanged("IsForwardBackwardVisible");
				}
				break;
			case 'T':
				if (propertyName == "TimeForwardBackward")
				{
					OnPropertyChanged("SeekDuration");
				}
				break;
			case 'P':
				if (propertyName == "PlaylistAddPosition")
				{
					OnPropertyChanged("PlaylistAddPositionMode");
				}
				break;
			case 'Q':
			case 'R':
				break;
			}
			break;
		case 10:
			switch (propertyName[0])
			{
			case 'V':
				if (propertyName == "VolumeFade")
				{
					_playback.Engine.VolumeFade = _settings.VolumeFade;
				}
				break;
			case 'S':
				if (propertyName == "ShowLyrics")
				{
					OnPropertyChanged("IsLyricsVisible");
				}
				break;
			case 'R':
				if (propertyName == "ReplaySong")
				{
					_playback.Engine.ReplaySong = _settings.ReplaySong;
				}
				break;
			case 'T':
			case 'U':
				break;
			}
			break;
		case 18:
			if (propertyName == "PlaylistTrackLimit")
			{
				OnPropertyChanged("PlaylistTrackLimitDisplay");
			}
			break;
		case 11:
		case 12:
		case 14:
		case 16:
			break;
			IL_01fe:
			LoadLibrary();
			break;
		}
	}

	private void ApplySettingEffects()
	{
		_playback.Engine.GaplessPlayback = _settings.GaplessPlayback;
		_playback.Engine.CrossfadeDuration = _settings.CrossfadeDuration;
		_playback.Engine.VolumeFade = _settings.VolumeFade;
		_playback.Engine.ReplaySong = _settings.ReplaySong;
	}

public void LoadLibrary() => _ = LoadLibraryTabsAsync(includePlaylists: false);

public async Task LoadLibraryAsync()
{
	using var operation = _uiOps.TryBegin(nameof(LoadLibrary));
	if (operation == null) return;
	int loadGeneration = BeginTabLoad("tab:songs");
	try
	{
		List<MusicTrack> tracks;
		(int TrackCount, int FolderCount, int FavoriteCount, int RecentPlayCount, int RecentAddCount, int MostPlayedCount) counts;
		string sortOrder = LibrarySortOrder;
		bool sortDescending = IsLibrarySortDescending;
		List<MusicTrack> snapshot = await GetManagedTracksSnapshotAsync();
		int sortVersion = LibrarySortVersion;
		counts = await Task.Run(() => _db.GetAllCounts());
		// The same canonical sort as every other surface: the Songs list used
		// to be sorted with a second, incomplete mapping (see SortItems).
		tracks = await Task.Run(() => SortItems(snapshot, LibrarySortCollection.Tracks, sortOrder, sortDescending).Take(5000).ToList());
		LogSortTrace("tracks", tracks, sortOrder, sortDescending);
		await DispatchAsync(delegate
		{
			MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishStarted("songs");
			Tracks.ReplaceAll(tracks);
			if (LibrarySortVersion != sortVersion) ApplyLibrarySortForScope("songs");
			MarkLibrarySortApplied("songs");
			if (HomeCards.Count >= 6)
			{
				HomeCards[0].Count = counts.TrackCount.ToString();
				HomeCards[1].Count = counts.FolderCount.ToString();
				HomeCards[2].Count = counts.FavoriteCount.ToString();
				HomeCards[3].Count = counts.RecentPlayCount.ToString();
				HomeCards[4].Count = counts.RecentAddCount.ToString();
				HomeCards[5].Count = counts.MostPlayedCount.ToString();
			}
			OnPropertyChanged("DisplayedTracks");
			MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishCompleted("songs");
			if (MusicPlayer.Diagnostics.NavigationProbe.Enabled)
				LogHelper.LogInfo($"[DISPLAYED-TRACKS-STEP] step=1-ReplaceAllAndDisplayedTracks count={tracks.Count}");
		});
	}
	catch (Exception ex)
	{
		_logger.LogError(ex, "LoadLibrary failed");
	}
	finally
	{
		EndTabLoad("tab:songs", loadGeneration);
	}
}

public void LoadLibraryFull()
{
	_ = LoadLibraryTabsAsync(includePlaylists: true);
}

private async Task LoadLibraryTabsAsync(bool includePlaylists)
{
	// All library views share one fresh snapshot so a completed load can never
	// leave a first-visit tab waiting on a later navigation-triggered query.
	InvalidateManagedTracksSnapshot();
	_preloadedArtistResult = null;

	var loads = new List<Task>
	{
		LoadLibraryAsync(),
		LoadAlbumsAsync(),
		LoadArtistsAsync(),
		LoadGenresAsync(),
		LoadFoldersAsync()
	};
	if (includePlaylists)
		loads.Add(LoadPlaylistsAsync());

	await Task.WhenAll(loads);
}

private readonly object _managedTracksSnapshotGate = new();
private Task<List<MusicTrack>>? _managedTracksSnapshotTask;

/// <summary>
/// One shared snapshot of the managed-folder tracks for all tab loaders.
///
/// Tracks, Albums, Artists and Genres each used to read the whole
/// <c>tracks</c> table on their own, so one refresh performed four full reads
/// (and four full table materialisations) of the same data.
/// </summary>
private Task<List<MusicTrack>> GetManagedTracksSnapshotAsync()
{
	lock (_managedTracksSnapshotGate)
	{
		_managedTracksSnapshotTask ??= Task.Run(() => _db.GetManagedFolderTracks());
		return _managedTracksSnapshotTask;
	}
}

private void InvalidateManagedTracksSnapshot()
{
	lock (_managedTracksSnapshotGate)
	{
		_managedTracksSnapshotTask = null;
	}
}

private string? NormalizeTrackPath(string? filePath)
{
	if (string.IsNullOrWhiteSpace(filePath))
		return null;

	try
	{
		return Path.GetFullPath(filePath.Trim())
			.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
	}
	catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
	{
		_logger.LogWarning(ex, "Ignoring invalid track path while pruning stale library data");
		return null;
	}
}

private HashSet<string> BuildActiveTrackPathSet(IEnumerable<MusicTrack> tracks)
{
	var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
	foreach (var track in tracks)
	{
		string? path = NormalizeTrackPath(track.FilePath);
		if (path != null)
			paths.Add(path);
	}

	return paths;
}

private HashSet<int> FindRemovedTrackIds(
	IEnumerable<MusicTrack> previousTracks,
	HashSet<string> activePaths,
	HashSet<int> activeTrackIds)
{
	var removedTrackIds = new HashSet<int>();
	foreach (var track in previousTracks)
	{
		string? path = NormalizeTrackPath(track.FilePath);
		if (!activeTrackIds.Contains(track.Id) || path == null || !activePaths.Contains(path))
			removedTrackIds.Add(track.Id);
	}

	return removedTrackIds;
}

private Dictionary<int, HashSet<int>> SnapshotPlaylistTrackMembership()
{
	var memberships = new Dictionary<int, HashSet<int>>();
	foreach (var playlist in _db.GetAllPlaylists())
		memberships[playlist.Id] = _db.GetPlaylistTracks(playlist.Id)
			.Select(track => track.Id)
			.ToHashSet();
	return memberships;
}

private void PurgePlaylistTrackReferences(
	IEnumerable<int> removedTrackIds,
	IReadOnlyDictionary<int, HashSet<int>> playlistTrackMembership)
{
	HashSet<int> trackIds = removedTrackIds.ToHashSet();
	if (trackIds.Count == 0)
		return;

	var affectedMemberships = playlistTrackMembership
		.SelectMany(membership => membership.Value
			.Where(trackId => trackIds.Contains(trackId))
			.Select(trackId => (membership.Key, TrackId: trackId)))
		.ToArray();
	if (affectedMemberships.Length == 0)
		return;

	_db.ExecuteInTransaction(() =>
	{
		foreach (var membership in affectedMemberships)
			_db.RemoveTrackFromPlaylist(membership.Key, membership.TrackId);
	});
}

private bool IsActiveTrack(MusicTrack track, HashSet<string> activePaths, HashSet<int> removedTrackIds)
{
	if (removedTrackIds.Contains(track.Id))
		return false;

	string? path = NormalizeTrackPath(track.FilePath);
	return path != null && activePaths.Contains(path);
}

private void KeepOnlyActiveTracks(
	BulkObservableCollection<MusicTrack> collection,
	HashSet<string> activePaths,
	HashSet<int> removedTrackIds)
{
	var activeTracks = collection
		.Where(track => IsActiveTrack(track, activePaths, removedTrackIds))
		.ToList();
	if (activeTracks.Count != collection.Count)
		collection.ReplaceAll(activeTracks);
}

private void PurgeInactiveTrackReferences(HashSet<string> activePaths, HashSet<int> removedTrackIds)
{
	foreach (var collection in new[]
	{
		Tracks,
		Artists,
		Albums,
		Genres,
		FavoriteTracks,
		RecentPlayTracks,
		RecentAddTracks,
		MostPlayedTracks,
		SearchResults,
		ArtistDetailTracks,
		AlbumDetailTracks,
		GenreDetailTracks,
		FolderDetailTracks,
		FilteredArtists,
		FilteredAlbums,
		FilteredGenres,
		PlaylistDetailTracks,
		PlaylistEditTracks,
		Queue
	})
	{
		KeepOnlyActiveTracks(collection, activePaths, removedTrackIds);
	}

	if (PendingTracksToAdd != null)
		PendingTracksToAdd.RemoveAll(track => !IsActiveTrack(track, activePaths, removedTrackIds));

	var engineQueue = _playback.Engine.Queue.ToList();
	for (int index = engineQueue.Count - 1; index >= 0; index--)
	{
		if (!IsActiveTrack(engineQueue[index], activePaths, removedTrackIds))
			_playback.Engine.RemoveFromQueue(index);
	}

	var engineCurrentTrack = _playback.Engine.CurrentTrack;
	if ((CurrentTrack != null && !IsActiveTrack(CurrentTrack, activePaths, removedTrackIds)) ||
		(engineCurrentTrack != null && !IsActiveTrack(engineCurrentTrack, activePaths, removedTrackIds)))
	{
		_playback.Engine.Stop();
		CurrentTrack = null;
		IsPlaying = false;
		Position = TimeSpan.Zero;
		Duration = TimeSpan.Zero;
		LoadLyrics(null);
	}

	PlaylistDetailTrackCount = PlaylistDetailTracks.Count;
	RefreshPlaylistDetailMeta();
	RefreshQueue();
	try
	{
		SaveQueueState();
	}
	catch (Exception ex)
	{
		_logger.LogError(ex, "Failed to persist the cleaned playback queue");
		ShowStatusBar("Failed to save the cleaned playback queue", 5000);
	}
}

public void UpdateHomeCardCounts() => _ = UpdateHomeCardCountsAsync();

public async Task UpdateHomeCardCountsAsync()
{
	using var operation = _uiOps.TryBegin(nameof(UpdateHomeCardCounts));
	if (operation == null) return;
	try
	{
		if (HomeCards.Count < 6)
		{
			_logger.LogWarning("UpdateHomeCardCounts: HomeCards.Count={Count}, skipping", HomeCards.Count);
			return;
		}
		(int TrackCount, int FolderCount, int FavoriteCount, int RecentPlayCount, int RecentAddCount, int MostPlayedCount) counts = await Task.Run(() => _db.GetAllCounts());
		_logger.LogInformation("UpdateHomeCardCounts: Tracks={TrackCount}, Folders={FolderCount}, Favorites={FavoriteCount}, RecentPlay={RecentPlayCount}, RecentAdd={RecentAddCount}, MostPlayed={MostPlayedCount}", counts.TrackCount, counts.FolderCount, counts.FavoriteCount, counts.RecentPlayCount, counts.RecentAddCount, counts.MostPlayedCount);
		await DispatchAsync(delegate
		{
			if (HomeCards.Count >= 6)
			{
				HomeCards[0].Count = counts.TrackCount.ToString();
				HomeCards[1].Count = counts.FolderCount.ToString();
				HomeCards[2].Count = counts.FavoriteCount.ToString();
				HomeCards[3].Count = counts.RecentPlayCount.ToString();
				HomeCards[4].Count = counts.RecentAddCount.ToString();
				HomeCards[5].Count = counts.MostPlayedCount.ToString();
			}
		});
		}
	catch (Exception ex)
	{
		_logger.LogError(ex, "UpdateHomeCardCounts failed");
	}
}

private void LoadAlbums() => _ = LoadAlbumsAsync();

private async Task LoadAlbumsAsync()
{
	using var operation = _uiOps.TryBegin(nameof(LoadAlbums));
	if (operation == null) return;
	int loadGeneration = BeginTabLoad("tab:albums");
	try
	{
		var swTotal = System.Diagnostics.Stopwatch.StartNew();
		var swFetch = System.Diagnostics.Stopwatch.StartNew();
		List<MusicTrack> snapshot = await GetManagedTracksSnapshotAsync();
		int sortVersion = LibrarySortVersion;
		List<MusicTrack> items = await Task.Run(() => BuildAlbumCards(snapshot));
		long fetchMs = swFetch.ElapsedMilliseconds;
		string sortOrder = LibrarySortOrder;
		bool sortDescending = IsLibrarySortDescending;
		var swSort = System.Diagnostics.Stopwatch.StartNew();
		List<MusicTrack> sortedAlbums = items.Count >= 2
			? await Task.Run(() => SortItems(items, LibrarySortCollection.Albums, sortOrder, sortDescending).ToList())
			: items;
		long sortMs = swSort.ElapsedMilliseconds;
		LogSortTrace("albums", sortedAlbums, sortOrder, sortDescending);
		var swPublish = System.Diagnostics.Stopwatch.StartNew();
		await ReplaceAllChunkedAsync(Albums, sortedAlbums);
		if (LibrarySortVersion != sortVersion) ApplyLibrarySortForScope("albums");
		MarkLibrarySortApplied("albums");
		RefilterLoadedCollection(Albums, "albums");
		long publishMs = swPublish.ElapsedMilliseconds;
		PerfTabData("albums", Albums.Count);
		OnPropertyChanged("HasNoMusic");
		if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST") == "1")
			LogHelper.LogInfo($"TAB-DATA albums fetchMs={fetchMs} sortMs={sortMs} publishMs={publishMs} totalMs={swTotal.ElapsedMilliseconds} count={sortedAlbums.Count}");
	}
	catch (Exception ex)
	{
		_logger.LogError(ex, "LoadAlbums failed");
	}
	finally
	{
		EndTabLoad("tab:albums", loadGeneration);
	}
}

private void LoadArtists() => _ = LoadArtistsAsync();

private async Task LoadArtistsAsync()
{
	using var operation = _uiOps.TryBegin(nameof(LoadArtists));
	if (operation == null) return;
	int loadGeneration = BeginTabLoad("tab:artists");
	try
	{
		(List<MusicTrack>, List<KeyValuePair<string, string>>) tuple = _preloadedArtistResult ?? (await BuildArtistItemsAsync());
		(List<MusicTrack> Items, List<KeyValuePair<string, string>> CachedImages) result = tuple;
		_preloadedArtistResult = null;
		await DispatchAsync(delegate
		{
			foreach (KeyValuePair<string, string> item in result.CachedImages)
			{
				ArtistImages[item.Key] = item.Value;
			}
			OnPropertyChanged("ArtistImages");
		});
		// Visible AsyncArtistImage cards resolve portraits lazily; no batch
		// decode of every artist path on first tab visit.
		// Sort BEFORE inserting (single pass) and fill progressively so the
		// WrapPanel never realizes all artist tiles inside one frame.
		int sortVersion = LibrarySortVersion;
		string sortOrder = LibrarySortOrder;
		bool sortDescending = IsLibrarySortDescending;
		List<MusicTrack> sortedArtists = await Task.Run(() => result.Items.Count >= 2
			? SortItems(result.Items, LibrarySortCollection.Artists, sortOrder, sortDescending).ToList()
			: result.Items);
		LogSortTrace("artists", sortedArtists, sortOrder, sortDescending);
		await ReplaceAllChunkedAsync(Artists, sortedArtists);
		if (LibrarySortVersion != sortVersion) ApplyLibrarySortForScope("artists");
		MarkLibrarySortApplied("artists");
		RefilterLoadedCollection(Artists, "artists");
		PerfTabData("artists", Artists.Count);
		OnPropertyChanged("HasNoMusic");
		// No eager fetch across off-screen artists: AsyncArtistImage requests
		// only the visible cards and the resolved portrait becomes permanent.
	}
	catch (Exception ex)
	{
		_logger.LogError(ex, "LoadArtists failed");
	}
	finally
	{
		EndTabLoad("tab:artists", loadGeneration);
	}
}

	/// <summary>
	/// One card per album, with the real aggregates of the album (track count,
	/// total duration, newest year) so the album grid can be sorted by them.
	/// </summary>
	private static List<MusicTrack> BuildAlbumCards(IEnumerable<MusicTrack> tracks) =>
		tracks
			.Where(t => !string.IsNullOrWhiteSpace(t.Album))
			.GroupBy(t => t.Album.Trim(), StringComparer.OrdinalIgnoreCase)
			.Select(g =>
			{
				MusicTrack representative = DatabaseService.PickCanonicalTrack(g) ?? g.First();
				string artist = g
					.Where(t => !string.IsNullOrWhiteSpace(t.Artist))
					.GroupBy(t => t.Artist.Trim(), StringComparer.OrdinalIgnoreCase)
					.OrderByDescending(x => x.Count())
					.ThenBy(x => x.Key, StringComparer.Ordinal)
					.FirstOrDefault()?.Key ?? string.Empty;

				return new MusicTrack
				{
					Id = representative.Id,
					Title = representative.Title,
					Album = g.Key,
					Artist = artist,
					AlbumArtist = artist,
					AlbumArtPath = representative.AlbumArtPath,
					FilePath = representative.FilePath,
					FolderPath = representative.FolderPath,
					Duration = representative.Duration,
					TrackNumber = representative.TrackNumber,
					CardTrackCount = g.Count(),
					CardTotalDuration = g.Sum(t => t.Duration),
					CardNewestYear = g.Max(t => t.Year),
					CardNewestDateAdded = g.Max(t => t.DateAdded)
				};
			})
			.ToList();

	/// <summary>One card per genre, with the real aggregates of the genre.</summary>
	private static List<MusicTrack> BuildGenreCards(IEnumerable<MusicTrack> tracks) =>
		tracks
			.Where(t => !string.IsNullOrWhiteSpace(t.Genre))
			.GroupBy(t => t.Genre.Trim(), StringComparer.OrdinalIgnoreCase)
			.Select(g =>
			{
				MusicTrack representative = g
					.OrderBy(t => t.Artist)
					.ThenBy(t => t.Album)
					.First();

				return new MusicTrack
				{
					Id = representative.Id,
					Title = representative.Title,
					Genre = g.Key,
					Artist = representative.Artist,
					Album = representative.Album,
					AlbumArtPath = representative.AlbumArtPath,
					FilePath = representative.FilePath,
					FolderPath = representative.FolderPath,
					Duration = representative.Duration,
					TrackNumber = representative.TrackNumber,
					CardTrackCount = g.Count(),
					CardTotalDuration = g.Sum(t => t.Duration),
					CardNewestYear = g.Max(t => t.Year),
					CardNewestDateAdded = g.Max(t => t.DateAdded)
				};
			})
			.ToList();

	private async Task<(List<MusicTrack> Items, List<KeyValuePair<string, string>> CachedImages)> BuildArtistItemsAsync()
	{
		List<MusicTrack> snapshot = await GetManagedTracksSnapshotAsync();
		return await Task.Run(delegate
		{
			List<MusicTrack> list = (from t in (from t in snapshot
					where !string.IsNullOrWhiteSpace(t.Artist)
					select t).GroupBy<MusicTrack, string>((MusicTrack t) => t.Artist.Trim(), StringComparer.OrdinalIgnoreCase).Select(delegate(IGrouping<string, MusicTrack> g)
				{
					MusicTrack musicTrack = (from t in g
						orderby t.Album, t.TrackNumber
						select t).First();
					// The snapshot is shared between the tab loaders, so the card is
					// a copy: mutating the shared instance would change the track
					// that is published in the Songs list as well.
					return new MusicTrack
					{
						Id = musicTrack.Id,
						Title = musicTrack.Title,
						Artist = g.Key,
						Album = musicTrack.Album,
						AlbumArtist = musicTrack.AlbumArtist,
						AlbumArtPath = musicTrack.AlbumArtPath,
						FilePath = musicTrack.FilePath,
						FolderPath = musicTrack.FolderPath,
						Duration = musicTrack.Duration,
						TrackNumber = musicTrack.TrackNumber,
						// Real aggregates of the artist, so sorting the artist grid
						// by track count / total duration / newest year means
						// something.
						CardTrackCount = g.Count(),
						CardTotalDuration = g.Sum(t => t.Duration),
						CardNewestYear = g.Max(t => t.Year),
						CardNewestDateAdded = g.Max(t => t.DateAdded)
					};
				})
				orderby t.Artist
				select t).ToList();
			List<KeyValuePair<string, string>> list2 = new List<KeyValuePair<string, string>>();
			foreach (MusicTrack item in list)
			{
				if (!string.IsNullOrWhiteSpace(item.Artist))
				{
					string cachedPath = _artistImages.GetCachedPath(item.Artist);
					if (cachedPath != null)
					{
						list2.Add(new KeyValuePair<string, string>(item.Artist, cachedPath));
					}
				}
			}
			return (Items: list, CachedImages: list2);
		});
	}

	private int _artistImagesNotifyQueued;

	/// <summary>
	/// Coalesces image-completion notifications into one per dispatcher turn.
	/// Every decoded artist image used to raise its own notification, so a cold
	/// grid could run N full binding refreshes for N images. With virtualization
	/// that is smaller, but a batch of visible decodes still triggered a storm.
	/// </summary>
	public void NotifyArtistImagesChanged()
	{
		if (Interlocked.Exchange(ref _artistImagesNotifyQueued, 1) == 1) return;

		Dispatcher? dispatcher = Application.Current?.Dispatcher;
		if (dispatcher == null || dispatcher.HasShutdownStarted)
		{
			Interlocked.Exchange(ref _artistImagesNotifyQueued, 0);
			OnPropertyChanged(nameof(ArtistImages));
			OnPropertyChanged(nameof(CurrentArtistName));
			return;
		}

		dispatcher.BeginInvoke(new Action(() =>
		{
			Interlocked.Exchange(ref _artistImagesNotifyQueued, 0);
			OnPropertyChanged(nameof(ArtistImages));
			// ArtistDetailCircle binds CurrentArtistName (full-res), not
			// ArtistImages: without this its binding never re-evaluates after
			// the async decode, leaving the placeholder until the next visit.
			OnPropertyChanged(nameof(CurrentArtistName));
		}), DispatcherPriority.Background);
	}

	/// <summary>
	/// Resolved artist portraits are permanent for the session: scrolling
	/// off-screen and back must be a synchronous cache hit, never a reload.
	/// This hook stays for existing callers but intentionally evicts nothing.
	/// </summary>
	public void TrimArtistImageCache(string? keepKey = null)
	{
		_ = keepKey;
	}

	private void PreloadArtistImages(List<KeyValuePair<string, string>> cachedImages, CancellationToken cancellationToken = default)
	{
		try
		{
			var coord = ImageLoading.ImageLoadingCoordinator.Instance;
			Parallel.ForEach(cachedImages, new ParallelOptions
			{
				MaxDegreeOfParallelism = 2,
				CancellationToken = cancellationToken
			}, item =>
			{
				if (string.IsNullOrWhiteSpace(item.Key) || string.IsNullOrWhiteSpace(item.Value)) return;
				if (ArtistImageCache.ContainsKey(item.Key)) return;
				try
				{
					var bi = ImageLoading.ImageDecoder.DecodeFromFile(item.Value, ImageLoading.ImageQuality.Medium);
					if (bi != null)
					{
						ArtistImageCache[item.Key] = bi;
						if (coord != null)
						{
							var key = ImageLoading.ArtistImageProvider.NormalizeKey(item.Key);
							if (!string.IsNullOrEmpty(key))
							{
								coord.MemoryCache.Set(key, ImageLoading.ImageKind.Artist, ImageLoading.ImageQuality.Medium, bi);
								coord.RememberArtistArtwork(item.Key, bi); // permanent; survives LRU/scroll
							}
						}
					}
				}
				catch { }
			});
		}
		catch { }
	}

	private async Task FetchMissingArtistImagesAsync(List<MusicTrack> items, CancellationToken cancellationToken = default)
	{
		// PERFTEST GATE: Skip artist image background fetch if MUSICPLAYER_PERFTEST_NOARTISTWARMUP=1 or NOWARMUP=1
		if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_NOARTISTWARMUP") == "1" ||
		    Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_NOWARMUP") == "1")
		{
			LogHelper.LogInfo("[ArtistImages] FetchMissingArtistImagesAsync SKIPPED (PERFTEST gate)");
			return;
		}

		try
		{
			// Filter on the calling (UI) thread — cheap dictionary/string reads.
			// The per-artist kick-off (file probes, regex, HTTP client setup) used
			// to run inline here: measured fetchKickMs=89 on the UI thread right
			// after a tab fill, which showed up as a ~118ms dropped frame.
			List<MusicTrack> missing = new List<MusicTrack>(items.Count);
			foreach (MusicTrack t in items)
			{
				if (string.IsNullOrWhiteSpace(t.Artist)) continue;
				if (ArtistImages.ContainsKey(t.Artist)) continue;
				if (IsUnknownArtist(t.Artist)) continue;
				if (t.Artist.Trim().Length <= 2) continue;
				missing.Add(t);
			}
			if (missing.Count == 0 || cancellationToken.IsCancellationRequested) return;

			await Task.Run(async delegate
			{
				SemaphoreSlim sem = new SemaphoreSlim(6);
				try
				{
					await Task.WhenAll(missing.Select((Func<MusicTrack, Task>)async delegate(MusicTrack track)
					{
						await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
						try
						{
							cancellationToken.ThrowIfCancellationRequested();
							string path = await _artistImages.GetArtistImageAsync(track.Artist, cancellationToken).ConfigureAwait(false);
							if (path != null)
							{
								cancellationToken.ThrowIfCancellationRequested();
								try
								{
									var bi = ImageLoading.ImageDecoder.DecodeFromFile(path, ImageLoading.ImageQuality.Medium);
									if (bi != null)
									{
										ArtistImageCache[track.Artist] = bi;
										var coord = ImageLoading.ImageLoadingCoordinator.Instance;
										if (coord != null)
										{
											var key = ImageLoading.ArtistImageProvider.NormalizeKey(track.Artist);
											if (!string.IsNullOrEmpty(key))
											{
												coord.MemoryCache.Set(key, ImageLoading.ImageKind.Artist, ImageLoading.ImageQuality.Medium, bi);
											}
										}
									}
								}
								catch { }
								await DispatchAsync(delegate
								{
									if (!ArtistImages.ContainsKey(track.Artist))
									{
										ArtistImages[track.Artist] = path;
										OnPropertyChanged(nameof(ArtistImages));
									}
								});
							}
						}
						catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
						{
						}
						catch (Exception ex)
						{
							_logger.LogWarning(ex, "Failed to fetch artist image: {Artist}", track.Artist);
						}
						finally
						{
							sem.Release();
						}
					}));
				}
				finally
				{
					sem.Dispose();
				}
			}, cancellationToken);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "FetchMissingArtistImagesAsync failed");
		}
	}

	private static bool IsUnknownArtist(string? artist)
	{
		if (string.IsNullOrWhiteSpace(artist))
		{
			return true;
		}
		switch (artist.Trim().ToLowerInvariant())
		{
		case "unknown":
		case "various":
		case "<unknown>":
		case "unknown artist":
		case "various artists":
		case "none":
		case "n/a":
		case ".misc":
		case "instrumental":
		case "soundtrack":
			return true;
		default:
			return false;
		}
	}

	private void LoadGenres() => _ = LoadGenresAsync();

	private async Task LoadGenresAsync()
	{
		using var operation = _uiOps.TryBegin(nameof(LoadGenres));
		if (operation == null) return;
		int loadGeneration = BeginTabLoad("tab:genres");
		try
		{
			List<MusicTrack> snapshot = await GetManagedTracksSnapshotAsync();
		int sortVersion = LibrarySortVersion;
			List<MusicTrack> genres = await Task.Run(() => (from g in (from t in snapshot
					where !string.IsNullOrWhiteSpace(t.Genre)
					select t).GroupBy<MusicTrack, string>((MusicTrack t) => t.Genre.Trim(), StringComparer.OrdinalIgnoreCase)
				select (from t in g
					orderby t.Artist, t.Album
					select t).First() into t
				orderby t.Genre
				select t).ToList());
			string sortOrder = LibrarySortOrder;
			bool sortDescending = IsLibrarySortDescending;
			List<MusicTrack> items = genres.Count >= 2
				? await Task.Run(() => SortItems(genres, LibrarySortCollection.Genres, sortOrder, sortDescending).ToList())
				: genres;
			LogSortTrace("genres", items, sortOrder, sortDescending);
			await DispatchAsync(delegate
			{
				Genres.ReplaceAll(items);
				if (LibrarySortVersion != sortVersion) ApplyLibrarySortForScope("genres");
				MarkLibrarySortApplied("genres");
				RefilterLoadedCollection(Genres, "genres");
				OnPropertyChanged("HasNoMusic");
			});
			PerfTabData("genres", Genres.Count);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "LoadGenres failed");
		}
		finally
		{
			EndTabLoad("tab:genres", loadGeneration);
		}
	}

	private void LoadFolders(CancellationToken token = default) => _ = LoadFoldersAsync(token);

	private async Task LoadFoldersAsync(CancellationToken token = default)
	{
		using var operation = _uiOps.TryBegin(nameof(LoadFolders));
		if (operation == null) return;
		int loadGeneration = BeginTabLoad("tab:folders");
		try
		{
			MusicPlayer.Diagnostics.NavigationProbe.RecordDataLoadStarted("folders");
			List<FolderItem> folderItems = await Task.Run(delegate
			{
				if (token.IsCancellationRequested) return new List<FolderItem>();
				List<ManagedMusicFolder> managedFolders = _db.GetManagedFolders();
				Dictionary<string, FolderAggregate> aggregates = _db.GetFolderAggregates();
				List<FolderItem> list = new List<FolderItem>();
				foreach (ManagedMusicFolder item in managedFolders)
				{
					aggregates.TryGetValue(item.Path, out FolderAggregate? aggregate);
					list.Add(new FolderItem
					{
						Name = item.Name,
						Path = item.Path,
						TrackCount = aggregate?.TrackCount ?? 0,
						TotalDuration = aggregate?.TotalDuration ?? 0,
						NewestYear = aggregate?.NewestYear ?? 0,
						NewestDateAdded = aggregate?.NewestDateAdded ?? 0,
						Id = item.Id,
						IsManaged = true
					});
				}
				return SortFolderItems(list);
			}, token);
			if (token.IsCancellationRequested) return;
			MusicPlayer.Diagnostics.NavigationProbe.RecordDataLoadCompleted("folders", folderItems.Count);
			await DispatchAsync(delegate
			{
				if (token.IsCancellationRequested) return;
				MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishStarted("folders");
				Folders.ReplaceAll(folderItems);
				LogFolderSortTrace(EffectiveSortCriterion(LibrarySortOrder, LibrarySortCollection.Folders));
				MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishCompleted("folders");
			});
			PerfTabData("folders", Folders.Count);
		}
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			_logger.LogError(ex, "LoadFolders failed");
		}
		finally
		{
			EndTabLoad("tab:folders", loadGeneration);
		}
	}

	private void LoadFolderDetail(string folderPath, CancellationToken token = default) => _ = LoadFolderDetailAsync(folderPath, token);

	private async Task LoadFolderDetailAsync(string folderPath, CancellationToken token = default)
	{
		using var operation = _uiOps.TryBegin(nameof(LoadFolderDetail));
		if (operation == null) return;
		string folderPath2 = folderPath;
		int loadGeneration = BeginTabLoad("view:folder_detail");
		try
		{
			MusicPlayer.Diagnostics.NavigationProbe.RecordDataLoadStarted("folder_detail");
			var loaded = await Task.Run(() =>
			{
				if (token.IsCancellationRequested)
					return (Tracks: new List<MusicTrack>(), Folders: new List<FolderItem>(), Crumbs: new List<FolderCrumb>(), CanAdd: true);

				// Explorer semantics: this level only; subfolders are listed
				// separately instead of being flattened into the track list.
				string full = Path.GetFullPath(folderPath2).TrimEnd('\\', '/');
				List<MusicTrack> immediate = _db.GetFolderTracks(folderPath2, includeHidden: ShowHiddenInFolders)
					.Where(track =>
					{
						try
						{
							string dir = Path.GetFullPath(Path.GetDirectoryName(track.FilePath) ?? string.Empty).TrimEnd('\\', '/');
							return string.Equals(dir, full, StringComparison.OrdinalIgnoreCase);
						}
						catch { return false; }
					})
					.ToList();

				var subfolders = new List<FolderItem>();
				try
				{
					foreach (string directory in Directory.EnumerateDirectories(folderPath2)
						.OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
					{
						subfolders.Add(new FolderItem { Name = Path.GetFileName(directory), Path = directory, IsManaged = false });
					}
				}
				catch { }

				var crumbs = new List<FolderCrumb> { new("Added Folders", null, false) };
				// Folder Details is always below the Added Folders root, so
				// adding a new library root is frozen at every level here.
				bool canAdd = false;
				var managedRoot = _db.GetManagedFolders()
					.Where(f => !string.IsNullOrEmpty(f.Path)
						&& (full.Equals(f.Path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
							|| full.StartsWith(f.Path.TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase)))
					.OrderByDescending(f => f.Path.TrimEnd('\\', '/').Length)
					.FirstOrDefault();
				string? root = managedRoot?.Path?.TrimEnd('\\', '/');
				if (root is not null)
				{
					string rootName = !string.IsNullOrWhiteSpace(managedRoot?.Name) ? managedRoot!.Name : Path.GetFileName(root);
					crumbs.Add(new FolderCrumb(string.IsNullOrEmpty(rootName) ? root : rootName, root, true));
					string relative = Path.GetRelativePath(root, full);
					string accum = root;
					if (relative != ".")
					{
						string[] parts = relative.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
						foreach (string part in parts)
						{
							accum = Path.Combine(accum, part);
							crumbs.Add(new FolderCrumb(part, accum, true));
						}
					}
				}
				else
				{
					string name = Path.GetFileName(full);
					crumbs.Add(new FolderCrumb(string.IsNullOrEmpty(name) ? full : name, full, true));
				}
				crumbs[^1] = crumbs[^1] with { IsCurrent = true };
				return (Tracks: immediate, Folders: subfolders, Crumbs: crumbs, CanAdd: canAdd);
			}, token);
			if (token.IsCancellationRequested) return;
			MusicPlayer.Diagnostics.NavigationProbe.RecordDataLoadCompleted("folder_detail", loaded.Tracks.Count);
			// Prefer the same synchronous display name (Folders item name);
			// never overwrite it with a bare file-name segment.
			string folderName = ResolveFolderDisplayName(folderPath2) ?? folderPath2;
			await DispatchAsync(delegate
			{
				if (token.IsCancellationRequested) return;
				MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishStarted("folder_detail");
				// One atomic swap: suppress per-change unified-row rebuilds
				// while tracks/subfolders/crumbs are replaced, refresh the
				// unified rows once, then (for an in-tab drill) flip the
				// Folders-tab display source — all in this single dispatcher
				// operation, before any render/layout pass can run.
				_suppressFolderDetailUnifiedRefresh = true;
				try
				{
					CurrentFolderName = folderName;
					FolderDetailTracks.ReplaceAll(loaded.Tracks);
					FolderDetailSubfolders.Clear();
					foreach (var subfolder in loaded.Folders) FolderDetailSubfolders.Add(subfolder);
					FolderBreadcrumbs.Clear();
					foreach (var crumb in loaded.Crumbs) FolderBreadcrumbs.Add(crumb);
				}
				finally
				{
					_suppressFolderDetailUnifiedRefresh = false;
				}
				RefreshFolderDetailUnifiedRows();
				CanAddFolderAtCurrentLevel = loaded.CanAdd;
				if (_pendingAllSongsFolderPath is { Length: > 0 } pendingPath
					&& string.Equals(pendingPath, folderPath2, StringComparison.OrdinalIgnoreCase)
					&& string.Equals(CurrentView, "songs", StringComparison.OrdinalIgnoreCase))
				{
					_pendingAllSongsFolderPath = null;
					_allSongsFolderPath = pendingPath;
					OnPropertyChanged(nameof(AllSongsFolderPath));
					OnPropertyChanged(nameof(IsAllSongsFolderDrilled));
					OnPropertyChanged(nameof(FoldersTabDisplayItems));
				}
				MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishCompleted("folder_detail");
			});
		}
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			_logger.LogError(ex, "LoadFolderDetail failed");
		}
		finally
		{
			EndTabLoad("view:folder_detail", loadGeneration);
		}
	}

	private void LoadArtistDetail(string artistName) => _ = LoadArtistDetailAsync(artistName);

	private async Task LoadArtistDetailAsync(string artistName)
	{
		using var operation = _uiOps.TryBegin(nameof(LoadArtistDetail));
		if (operation == null) return;
		string artistName2 = artistName;
		try
		{
			CurrentArtistName = artistName2;
			List<MusicTrack> tracks = await Task.Run(() => _db.GetArtistDetailTracks(artistName2));
			List<MusicTrack> albums = (from t in tracks
				where !string.IsNullOrEmpty(t.Album)
				group t by t.Album into g
				select g.First()).ToList();
			// Resolve canonical covers off the UI thread BEFORE publishing: the
			// card bindings evaluate synchronously at realization and must never
			// hit the database (a full-table scan per card = dropped frames).
			await Task.Run(() =>
			{
				List<MusicTrack> all = _db.GetAllTracks();
				AlbumCoverTracks.Clear();
				foreach (string rawKey in albums.Select(a => a.Album).Distinct(StringComparer.OrdinalIgnoreCase))
				{
					string key = (rawKey ?? string.Empty).Trim();
					if (string.IsNullOrEmpty(key)) continue;
					MusicTrack? cover = DatabaseService.PickCanonicalTrack(
						all.Where(t => string.Equals(t.Album?.Trim(), key, StringComparison.OrdinalIgnoreCase)));
					if (cover != null) AlbumCoverTracks[key] = cover;
				}
			});
			await DispatchAsync(delegate
			{
				ArtistDetailActiveTab = "tracks";
				ArtistDetailTracks.ReplaceAll(tracks);
				ArtistAlbums.ReplaceAll(albums);
				ArtistAlbumCount = albums.Count;
				ArtistTrackCount = tracks.Count;
				LogHelper.LogInfo($"LoadArtistDetail: '{artistName2}' tracks={tracks.Count} albums={albums.Count}");
				ArtistCollage1 = ((albums.Count > 0) ? albums[0].AlbumArtPath : string.Empty);
				ArtistCollage2 = ((albums.Count > 1) ? albums[1].AlbumArtPath : string.Empty);
				ArtistCollage3 = ((albums.Count > 2) ? albums[2].AlbumArtPath : string.Empty);
				ArtistCollage4 = ((albums.Count > 3) ? albums[3].AlbumArtPath : string.Empty);
				OnPropertyChanged("ArtistCollage1");
				OnPropertyChanged("ArtistCollage2");
				OnPropertyChanged("ArtistCollage3");
				OnPropertyChanged("ArtistCollage4");
			});
			if (ArtistImages.ContainsKey(artistName2))
			{
				return;
			}
			string cached = await Task.Run(() => _artistImages.GetCachedPath(artistName2));
			if (cached != null)
			{
				await DispatchAsync(delegate
				{
					ArtistImages[artistName2] = cached;
					OnPropertyChanged("ArtistImages");
				});
				return;
			}
			string fetched = await _artistImages.GetArtistImageAsync(artistName2, _uiOps.Token);
			if (fetched != null)
			{
				await DispatchAsync(delegate
				{
					ArtistImages[artistName2] = fetched;
					OnPropertyChanged("ArtistImages");
				});
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "LoadArtistDetail failed");
		}
	}

	private void LoadGenreDetail(string genre)
	{
		CurrentGenreName = genre;
		List<MusicTrack> tracks = _db.GetGenreTracks(genre);
		for (int i = 0; i < tracks.Count; i++)
			tracks[i].TrackNumber = i + 1;
		GenreDetailTracks.ReplaceAll(tracks);
		OnPropertyChanged("GenreDetailDurationText");
	}

	private void LoadAlbumDetail(string albumName, string artistName, MusicTrack? artSource = null) => _ = LoadAlbumDetailAsync(albumName, artistName, artSource);

	private async Task LoadAlbumDetailAsync(string albumName, string artistName, MusicTrack? artSource = null)
	{
		using var operation = _uiOps.TryBegin(nameof(LoadAlbumDetail));
		if (operation == null) return;
		string albumName2 = albumName;
		string artistName2 = artistName;
		try
		{
			// Publish the title synchronously so the detail page shows the right
			// header on the very first frame of the hero morph — the DB query below
			// is async and would otherwise let the previous album's title linger.
			if (!string.Equals(CurrentAlbumName, albumName2, StringComparison.Ordinal))
			{
				CurrentAlbumName = albumName2;
				OnPropertyChanged("CurrentAlbumName");
			}
			// Clear the rest of the stale album-detail state synchronously too:
			// non-hero entries (artist-page / list rows) reveal the page instantly,
			// and the async DB query lands ~3 frames later — long enough to flash
			// the PREVIOUS album's artist, cover and tracks (seen when two albums
			// share a title, e.g. two "Unknown Album"s by different artists).
			// The clicked card's own track (same album) is published as provisional
			// art when available; otherwise the art area falls back to the neutral
			// placeholder — never a wrong cover.
			bool sameTarget = string.Equals(CurrentAlbumName, albumName2, StringComparison.Ordinal)
				&& !string.IsNullOrEmpty(artistName2)
				&& string.Equals(CurrentAlbumArtist, artistName2, StringComparison.Ordinal)
				&& AlbumDetailTracks.Count > 0;
			if (!sameTarget)
			{
				string artistSync = artistName2 ?? string.Empty;
				if (!string.Equals(CurrentAlbumArtist, artistSync, StringComparison.Ordinal))
				{
					CurrentAlbumArtist = artistSync;
					OnPropertyChanged("CurrentAlbumArtist");
				}
				if (!string.IsNullOrEmpty(CurrentAlbumYear))
				{
					CurrentAlbumYear = string.Empty;
					OnPropertyChanged("CurrentAlbumYear");
				}
				if (!ReferenceEquals(CurrentAlbumArtTrack, artSource))
				{
					CurrentAlbumArtTrack = artSource;
					OnPropertyChanged("CurrentAlbumArtTrack");
				}
				if (AlbumDetailTracks.Count > 0)
				{
					AlbumDetailTracks.ReplaceAll(new List<MusicTrack>());
					AlbumDetailTrackCount = 0;
					OnPropertyChanged("AlbumDetailTrackCount");
				}
			}
			(List<MusicTrack>, string) tuple = await Task.Run(() => _db.GetAlbumDetail(albumName2));
			List<MusicTrack> tracks = tuple.Item1;
			string artist = tuple.Item2;
			int? year = tracks.FirstOrDefault((MusicTrack t) => t.Year > 0)?.Year;
			MusicTrack artTrack = tracks.FirstOrDefault();
			await DispatchAsync(delegate
			{
				CurrentAlbumName = albumName2;
				CurrentAlbumArtist = artistName2 ?? artist;
				CurrentAlbumYear = ((year.HasValue && year.Value > 0) ? year.Value.ToString() : "Unknown Year");
				CurrentAlbumArtTrack = artTrack;
				AlbumDetailTrackCount = tracks.Count;
				for (int i = 0; i < tracks.Count; i++)
					tracks[i].TrackNumber = i + 1;
				AlbumDetailTracks.ReplaceAll(tracks);
				OnPropertyChanged("CurrentAlbumName");
				OnPropertyChanged("CurrentAlbumArtist");
				OnPropertyChanged("CurrentAlbumYear");
				OnPropertyChanged("CurrentAlbumArtTrack");
				OnPropertyChanged("AlbumDetailTrackCount");
			});
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "LoadAlbumDetail failed");
		}
	}

	private void LoadPlaylistDetail(int playlistId, string playlistName) => _ = LoadPlaylistDetailAsync(playlistId, playlistName);

	private async Task LoadPlaylistDetailAsync(int playlistId, string playlistName)
	{
		using var operation = _uiOps.TryBegin(nameof(LoadPlaylistDetail));
		if (operation == null) return;
		try
		{
			List<MusicTrack> tracks = await Task.Run(() => _db.GetPlaylistTracks(playlistId).ToList());
			await DispatchAsync(delegate
			{
				CurrentPlaylistId = playlistId;
				CurrentPlaylistName = playlistName;
				PlaylistDetailTrackCount = tracks.Count;
				for (int i = 0; i < tracks.Count; i++)
					tracks[i].TrackNumber = i + 1;
				PlaylistDetailTracks.ReplaceAll(tracks);
				OnPropertyChanged("CurrentPlaylistName");
				OnPropertyChanged("PlaylistDetailTrackCount");
				RefreshPlaylistDetailMeta();
			});
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "LoadPlaylistDetail failed");
		}
	}

	public void NavigateToPlaylist(int playlistId, string playlistName)
	{
		_viewHistory.Push(CurrentView);
		CurrentView = "playlist_detail";
		LoadPlaylistDetail(playlistId, playlistName);
		OnPropertyChanged("CanNavigateBack");
	}

	private void LoadPlaylists() => _ = LoadPlaylistsAsync();

	private async Task LoadPlaylistsAsync()
	{
		using var operation = _uiOps.TryBegin(nameof(LoadPlaylists));
		if (operation == null) return;
		try
		{
			List<PlaylistViewModel> items = await Task.Run(delegate
			{
				List<Playlist> allPlaylists = _db.GetAllPlaylists();
				Dictionary<int, int> allPlaylistTrackCounts = _db.GetAllPlaylistTrackCounts();
				List<PlaylistViewModel> list = new List<PlaylistViewModel>();
				foreach (Playlist item in allPlaylists)
				{
					list.Add(new PlaylistViewModel(item)
					{
						TrackCount = allPlaylistTrackCounts.GetValueOrDefault(item.Id, 0)
					});
				}
				return list;
			});
			await DispatchAsync(delegate
			{
				Playlists.ReplaceAll(items);
			});
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "LoadPlaylists failed");
		}
	}

	private void LoadFavoriteTracks(CancellationToken token = default) => _ = LoadFavoriteTracksAsync(token);

	private async Task LoadFavoriteTracksAsync(CancellationToken token = default)
	{
		using var operation = _uiOps.TryBegin(nameof(LoadFavoriteTracks));
		if (operation == null) return;
		int loadGeneration = BeginTabLoad("view:favorites");
		try
		{
			MusicPlayer.Diagnostics.NavigationProbe.RecordDataLoadStarted("favorites");
			IReadOnlyList<MusicTrack> tracks = await Task.Run(() =>
			{
				if (token.IsCancellationRequested) return (IReadOnlyList<MusicTrack>)Array.Empty<MusicTrack>();
				return SortItems(_db.GetFavoriteTracks(), LibrarySortCollection.Tracks, LibrarySortOrder, IsLibrarySortDescending);
			}, token);
			if (token.IsCancellationRequested) return;
			MusicPlayer.Diagnostics.NavigationProbe.RecordDataLoadCompleted("favorites", tracks.Count);
			int sortVersion = LibrarySortVersion;
			await DispatchAsync(delegate
			{
				if (token.IsCancellationRequested) return;
				if (!string.Equals(CurrentView, "favorites", StringComparison.OrdinalIgnoreCase)) return;
				var publishStart = Stopwatch.GetTimestamp();
				MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishStarted("favorites");
				FavoriteTracks.ReplaceAll(tracks);
				if (LibrarySortVersion != sortVersion) ApplyLibrarySortForScope("favorites");
				MarkLibrarySortApplied("favorites");
				MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishCompleted("favorites");
				LogHelper.LogInfo($"[NAV-PUBLISH] favorites count={tracks.Count} publishMs={(Stopwatch.GetTimestamp() - publishStart) * 1000.0 / Stopwatch.Frequency:0.00}");
			});
		}
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			_logger.LogError(ex, "LoadFavoriteTracks failed");
		}
		finally
		{
			EndTabLoad("view:favorites", loadGeneration);
		}
	}

	private void LoadRecentPlayTracks(CancellationToken token = default) => _ = LoadRecentPlayTracksAsync(token);

	private async Task LoadRecentPlayTracksAsync(CancellationToken token = default)
	{
		using var operation = _uiOps.TryBegin(nameof(LoadRecentPlayTracks));
		if (operation == null) return;
		int loadGeneration = BeginTabLoad("view:recent");
		try
		{
			MusicPlayer.Diagnostics.NavigationProbe.RecordDataLoadStarted("recent");
			IReadOnlyList<MusicTrack> tracks = await Task.Run(() =>
			{
				if (token.IsCancellationRequested) return (IReadOnlyList<MusicTrack>)Array.Empty<MusicTrack>();
				return SortItems(_db.GetRecentPlay(), LibrarySortCollection.Tracks, LibrarySortOrder, IsLibrarySortDescending);
			}, token);
			if (token.IsCancellationRequested) return;
			MusicPlayer.Diagnostics.NavigationProbe.RecordDataLoadCompleted("recent", tracks.Count);
			int sortVersion = LibrarySortVersion;
			await DispatchAsync(delegate
			{
				if (token.IsCancellationRequested) return;
				if (!string.Equals(CurrentView, "recent", StringComparison.OrdinalIgnoreCase)) return;
				var publishStart = Stopwatch.GetTimestamp();
				MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishStarted("recent");
				RecentPlayTracks.ReplaceAll(tracks);
				if (LibrarySortVersion != sortVersion) ApplyLibrarySortForScope("recent_play");
				MarkLibrarySortApplied("recent_play");
				MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishCompleted("recent");
				LogHelper.LogInfo($"[NAV-PUBLISH] recent count={tracks.Count} publishMs={(Stopwatch.GetTimestamp() - publishStart) * 1000.0 / Stopwatch.Frequency:0.00}");
			});
		}
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			_logger.LogError(ex, "LoadRecentPlayTracks failed");
		}
		finally
		{
			EndTabLoad("view:recent", loadGeneration);
		}
	}

	private void LoadRecentAddTracks(CancellationToken token = default) => _ = LoadRecentAddTracksAsync(token);

	private async Task LoadRecentAddTracksAsync(CancellationToken token = default)
	{
		using var operation = _uiOps.TryBegin(nameof(LoadRecentAddTracks));
		if (operation == null) return;
		int loadGeneration = BeginTabLoad("view:recent_add");
		try
		{
			MusicPlayer.Diagnostics.NavigationProbe.RecordDataLoadStarted("recent_add");
			IReadOnlyList<MusicTrack> tracks = await Task.Run(() =>
			{
				if (token.IsCancellationRequested) return (IReadOnlyList<MusicTrack>)Array.Empty<MusicTrack>();
				return SortItems(_db.GetRecentAdd(), LibrarySortCollection.Tracks, LibrarySortOrder, IsLibrarySortDescending);
			}, token);
			if (token.IsCancellationRequested) return;
			MusicPlayer.Diagnostics.NavigationProbe.RecordDataLoadCompleted("recent_add", tracks.Count);
			int sortVersion = LibrarySortVersion;
			await DispatchAsync(delegate
			{
				if (token.IsCancellationRequested) return;
				if (!string.Equals(CurrentView, "recent_add", StringComparison.OrdinalIgnoreCase)) return;
				var publishStart = Stopwatch.GetTimestamp();
				MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishStarted("recent_add");
				RecentAddTracks.ReplaceAll(tracks);
				if (LibrarySortVersion != sortVersion) ApplyLibrarySortForScope("recent_add");
				MarkLibrarySortApplied("recent_add");
				MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishCompleted("recent_add");
				LogHelper.LogInfo($"[NAV-PUBLISH] recent_add count={tracks.Count} publishMs={(Stopwatch.GetTimestamp() - publishStart) * 1000.0 / Stopwatch.Frequency:0.00}");
			});
		}
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			_logger.LogError(ex, "LoadRecentAddTracks failed");
		}
		finally
		{
			EndTabLoad("view:recent_add", loadGeneration);
		}
	}

	private void LoadMostPlayedTracks(CancellationToken token = default) => _ = LoadMostPlayedTracksAsync(token);

	private async Task LoadMostPlayedTracksAsync(CancellationToken token = default)
	{
		using var operation = _uiOps.TryBegin(nameof(LoadMostPlayedTracks));
		if (operation == null) return;
		int loadGeneration = BeginTabLoad("view:most_played");
		try
		{
			MusicPlayer.Diagnostics.NavigationProbe.RecordDataLoadStarted("most_played");
			IReadOnlyList<MusicTrack> tracks = await Task.Run(() =>
			{
				if (token.IsCancellationRequested) return (IReadOnlyList<MusicTrack>)Array.Empty<MusicTrack>();
				return SortItems(_db.GetMostPlay(), LibrarySortCollection.Tracks, LibrarySortOrder, IsLibrarySortDescending);
			}, token);
			if (token.IsCancellationRequested) return;
			MusicPlayer.Diagnostics.NavigationProbe.RecordDataLoadCompleted("most_played", tracks.Count);
			int sortVersion = LibrarySortVersion;
			await DispatchAsync(delegate
			{
				if (token.IsCancellationRequested) return;
				if (!string.Equals(CurrentView, "most_played", StringComparison.OrdinalIgnoreCase)) return;
				var publishStart = Stopwatch.GetTimestamp();
				MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishStarted("most_played");
				MostPlayedTracks.ReplaceAll(tracks);
				if (LibrarySortVersion != sortVersion) ApplyLibrarySortForScope("most_played");
				MarkLibrarySortApplied("most_played");
				MusicPlayer.Diagnostics.NavigationProbe.RecordCollectionPublishCompleted("most_played");
				LogHelper.LogInfo($"[NAV-PUBLISH] most_played count={tracks.Count} publishMs={(Stopwatch.GetTimestamp() - publishStart) * 1000.0 / Stopwatch.Frequency:0.00}");
			});
		}
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			_logger.LogError(ex, "LoadMostPlayedTracks failed");
		}
		finally
		{
			EndTabLoad("view:most_played", loadGeneration);
		}
	}

	private void LoadLyrics(MusicTrack? track)
	{
		DispatcherTimer? lyricAdvanceTimer = _lyricAdvanceTimer;
		if (lyricAdvanceTimer != null)
		{
			lyricAdvanceTimer.Stop();
		}
		_lyricAdvanceTimer = null;
		Lyrics.Clear();
		CurrentLyricText = string.Empty;
		CurrentLyricIndex = -1;
		LyricsSourcePath = string.Empty;
		TryCancel(_lyricsLoadCts);
		_lyricsLoadCts = null;
		_lyricsLoadTrackPath = null;
		_lyricsResolvedTrackPath = null;
		long generation = Interlocked.Increment(ref _lyricsLoadGeneration);
		if (track == null || string.IsNullOrEmpty(track.FilePath))
		{
			return;
		}

		var loadCts = new CancellationTokenSource();
		_lyricsLoadCts = loadCts;
		_lyricsLoadTrackPath = track.FilePath;
		if (!_backgroundTaskRegistry.TryStart(
			"LoadLyrics",
			lifetimeToken => LoadLyricsAsync(track, generation, loadCts, lifetimeToken)))
		{
			_lyricsLoadCts = null;
			_lyricsLoadTrackPath = null;
			loadCts.Dispose();
		}
	}

	private async Task LoadLyricsAsync(
		MusicTrack track,
		long generation,
		CancellationTokenSource loadCts,
		CancellationToken lifetimeToken)
	{
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(loadCts.Token, lifetimeToken);
		try
		{
			LyricParser? lyricParser = await LyricParser.FindLyricForTrackAsync(
				track.FilePath,
				linked.Token).ConfigureAwait(false);
			linked.Token.ThrowIfCancellationRequested();
			if (lyricParser == null)
			{
				await DispatchAsync(() =>
				{
					if (!linked.IsCancellationRequested &&
						generation == Interlocked.Read(ref _lyricsLoadGeneration) &&
						string.Equals(CurrentTrack?.FilePath, track.FilePath, StringComparison.OrdinalIgnoreCase))
					{
						_lyricsResolvedTrackPath = track.FilePath;
					}
				}).ConfigureAwait(false);
				return;
			}

			await DispatchAsync(() =>
			{
				if (linked.IsCancellationRequested ||
					generation != Interlocked.Read(ref _lyricsLoadGeneration) ||
					!string.Equals(CurrentTrack?.FilePath, track.FilePath, StringComparison.OrdinalIgnoreCase))
				{
					return;
				}

				foreach (LyricLine line in lyricParser.Lines)
				{
					Lyrics.Add(line);
				}
				LyricsSourcePath = Path.ChangeExtension(track.FilePath, ".lrc");
				_lyricsResolvedTrackPath = track.FilePath;
			}).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (linked.IsCancellationRequested)
		{
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Unable to load lyrics for {TrackPath}", track.FilePath);
		}
		finally
		{
			if (ReferenceEquals(_lyricsLoadCts, loadCts))
			{
				_lyricsLoadCts = null;
				_lyricsLoadTrackPath = null;
			}
			loadCts.Dispose();
		}
	}

	private void UpdateLyricProgress(TimeSpan pos)
	{
		if (Lyrics.Count == 0)
		{
			return;
		}
		// Same sign convention as WinUI: a positive offset delays the lyrics
		// (the effective position lags the playback position).
		if (LyricsSpeedOffset != 0.0)
		{
			pos -= TimeSpan.FromSeconds(LyricsSpeedOffset);
		}
		int num = CurrentLyricIndex;
		for (int num2 = Lyrics.Count - 1; num2 >= 0; num2--)
		{
			if (pos >= Lyrics[num2].Time)
			{
				num = num2;
				break;
			}
		}
		if (num >= 0 && (CurrentLyricIndex != num || !Lyrics[num].IsCurrent))
		{
			if (CurrentLyricIndex >= 0 && CurrentLyricIndex < Lyrics.Count && CurrentLyricIndex != num)
			{
				Lyrics[CurrentLyricIndex].IsCurrent = false;
			}
			CurrentLyricIndex = num;
			CurrentLyricText = Lyrics[num].Text;
			Lyrics[num].IsCurrent = true;
		}
		ScheduleNextLyricTransition(pos);
	}

	private void ScheduleNextLyricTransition(TimeSpan pos)
	{
		_lyricAdvanceTimer?.Stop();
		if (!IsPlaying || Lyrics.Count == 0 || CurrentLyricIndex < 0 || CurrentLyricIndex >= Lyrics.Count)
		{
			return;
		}
		int num = CurrentLyricIndex + 1;
		if (num >= Lyrics.Count)
		{
			return;
		}
		double num2 = (Lyrics[num].Time - pos).TotalMilliseconds;
		if (num2 <= 0.0)
		{
			num2 = 50.0;
		}
		float valueOrDefault = (_playback?.Engine?.Speed).GetValueOrDefault(1f);
		if (valueOrDefault > 0f)
		{
			num2 /= (double)valueOrDefault;
		}
		if (_lyricAdvanceTimer == null)
		{
			_lyricAdvanceTimer = new DispatcherTimer();
			_lyricAdvanceTimer.Tick += delegate
			{
				_lyricAdvanceTimer?.Stop();
				UpdateLyricProgress(_playback?.Engine?.Position ?? TimeSpan.Zero);
			};
		}
		_lyricAdvanceTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1.0, num2));
		_lyricAdvanceTimer.Start();
	}
	private void SeekToLyric(LyricLine? line)
	{
		if (line != null)
		{
			_playback.Seek(line.Time);
		}
	}

	public void RefreshLyricHighlight()
	{
		UpdateLyricProgress(_playback?.Engine?.Position ?? TimeSpan.Zero);
	}

	private List<MusicTrack> GetContextTracks()
	{
		return CurrentView switch
		{
			"favorites" => FavoriteTracks.ToList(), 
			"recent" => RecentPlayTracks.ToList(), 
			"recent_add" => RecentAddTracks.ToList(), 
			"most_played" => MostPlayedTracks.ToList(), 
			"folder_detail" => FolderDetailTracks.ToList(), 
			"artist_detail" => ArtistDetailTracks.ToList(), 
			"album_detail" => AlbumDetailTracks.ToList(), 
			"genre_detail" => GenreDetailTracks.ToList(), 
			"albums" => Albums.ToList(), 
			"artists" => Artists.ToList(), 
			"genres" => Genres.ToList(), 
			"search" => SearchResults.ToList(), 
			_ => Tracks.ToList(), 
		};
	}

	private static readonly string[] LibrarySortScopes =
		["songs", "artists", "albums", "genres", "folders", "favorites", "recent_play", "recent_add", "most_played", "folder_detail"];

	private readonly HashSet<string> _pendingLibrarySorts = new(StringComparer.Ordinal);

	/// <summary>
	/// Incremented whenever the sort order or the direction changes. The tab
	/// loaders capture it before their (asynchronous) work and re-apply the sort
	/// when it changed in the meantime - otherwise a sort chosen while a tab was
	/// loading would be overwritten by the loader.
	/// </summary>
	private int _librarySortVersion;

	private int LibrarySortVersion => Volatile.Read(ref _librarySortVersion);

	private void BumpLibrarySortVersion()
	{
		Interlocked.Increment(ref _librarySortVersion);
	}

	/// <summary>
	/// Applies the library sort order.
	///
	/// Only the collection that is on screen is sorted right away; the others
	/// are marked as pending and sorted when their tab/view becomes visible.
	/// Sorting all eight collections (each a full Reset of a collection that can
	/// hold thousands of items) on every sort-option change was pure waste.
	/// </summary>
	private void ApplyLibrarySort()
	{
		BumpLibrarySortVersion();
		_pendingLibrarySorts.Clear();
		string visible = CurrentSortScope();
		if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST") == "1")
			LogHelper.LogInfo($"SORT-SCOPE scope={visible} view={CurrentView} tab={CurrentTab} key={LibrarySortOrder} desc={IsLibrarySortDescending}");
		foreach (string scope in LibrarySortScopes)
		{
			if (scope == visible) ApplyLibrarySortForScope(scope);
			else _pendingLibrarySorts.Add(scope);
		}

		// The visible search results are a filtered copy of the current source;
		// they have to follow the new order as well.
		ResortSearchResults();
	}

	private void ResortSearchResults()
	{
		if (!IsSearchActive || SearchResults.Count < 2) return;

		LibrarySortCollection collection = CurrentSortScope() == "artists"
			? LibrarySortCollection.Artists
			: LibrarySortCollection.Tracks;
		SearchResults.ReplaceAll(SortItems(SearchResults, collection, LibrarySortOrder, IsLibrarySortDescending));
		LogSortTrace("search", SearchResults.ToList(), LibrarySortOrder, IsLibrarySortDescending);
	}

	private bool ApplyLibrarySortForScope(string scope)
	{
		switch (scope)
		{
			case "songs": return SortCollection(Tracks, LibrarySortCollection.Tracks);
			case "artists": return SortCollection(Artists, LibrarySortCollection.Artists);
			case "albums": return SortCollection(Albums, LibrarySortCollection.Albums);
			case "genres": return SortCollection(Genres, LibrarySortCollection.Genres);
			case "folders": SortFolders(); return true;
			case "favorites": return SortCollection(FavoriteTracks, LibrarySortCollection.Tracks);
			case "recent_play": return SortCollection(RecentPlayTracks, LibrarySortCollection.Tracks);
			case "recent_add": return SortCollection(RecentAddTracks, LibrarySortCollection.Tracks);
			case "most_played": return SortCollection(MostPlayedTracks, LibrarySortCollection.Tracks);
			case "folder_detail": return SortCollection(FolderDetailTracks, LibrarySortCollection.Tracks);
			default: return false;
		}
	}

	private void ApplyPendingLibrarySortForScope(string scope)
	{
		if (string.IsNullOrEmpty(scope)) return;
		if (!_pendingLibrarySorts.Contains(scope)) return;

		// The collection may still be empty (its tab has not loaded yet). The
		// pending flag is only consumed when the sort was really applied, so the
		// sort is not lost while the tab is still loading.
		if (ApplyLibrarySortForScope(scope))
		{
			_pendingLibrarySorts.Remove(scope);
		}
	}

	/// <summary>Marks a scope as sorted (used by the loaders, which sort canonically).</summary>
	private void MarkLibrarySortApplied(string scope)
	{
		if (!string.IsNullOrEmpty(scope)) _pendingLibrarySorts.Remove(scope);
	}

	/// <summary>The collection the user is currently looking at.</summary>
	private string CurrentSortScope()
	{
		if (CurrentView == "songs")
		{
			return CurrentTab switch
			{
				"artists" => "artists",
				"albums" => "albums",
				"genres" => "genres",
				"folders" => "folders",
				_ => "songs"
			};
		}

		return CurrentView switch
		{
			"favorites" => "favorites",
			"recent" => "recent_play",
			"recent_add" => "recent_add",
			"most_played" => "most_played",
			"folders" => "folders",
			"folder_detail" => "folder_detail",
			_ => "songs"
		};
	}

	private IReadOnlyList<MusicTrack> SortItems(IEnumerable<MusicTrack> tracks, LibrarySortCollection collection)
		=> SortItems(tracks, collection, LibrarySortOrder, IsLibrarySortDescending);

	/// <summary>
	/// The one and only library sort.
	///
	/// Every surface (Songs list, Albums, Artists, Genres, Favourites, Recent,
	/// Most played) goes through this function, so the same sort option produces
	/// the same order everywhere and stays the same after a reload.
	///
	/// The order is defined by two values:
	///   * the criterion ("title", "artist", "album", "year", "duration",
	///     "size", "date_added", "folder", "random");
	///   * the direction (ascending / descending).
	///
	/// The previous implementation had a second, incomplete mapping for the
	/// Songs list (title_az/title_za/artist/album/folder/random all collapsed
	/// into "title", and duration/size/year were inverted), which is why the
	/// order looked different per tab and reverted after a library refresh.
	/// </summary>
	internal static IReadOnlyList<MusicTrack> SortItems(
		IEnumerable<MusicTrack> tracks,
		LibrarySortCollection collection,
		string librarySortOrder,
		bool isDescending)
		=> LibrarySortHelper.SortItems(tracks, collection, librarySortOrder, isDescending);

	internal static string EffectiveSortCriterion(string? criterion, LibrarySortCollection collection)
		=> LibrarySortHelper.EffectiveSortCriterion(criterion, collection);

	private static IEnumerable<MusicTrack> Shuffle(IReadOnlyList<MusicTrack> items)
	{
		var buffer = items.ToList();
		var random = new Random();
		for (int i = buffer.Count - 1; i > 0; i--)
		{
			int j = random.Next(i + 1);
			(buffer[i], buffer[j]) = (buffer[j], buffer[i]);
		}

		return buffer;
	}
	private bool SortCollection(ObservableCollection<MusicTrack> tracks, LibrarySortCollection collection)
	{
		if (tracks.Count < 2)
		{
			return false;
		}
		IReadOnlyList<MusicTrack> sorted = SortItems(tracks, collection, LibrarySortOrder, IsLibrarySortDescending);
		LogSortTrace(collection.ToString().ToLowerInvariant(), sorted, LibrarySortOrder, IsLibrarySortDescending);
		if (tracks is BulkObservableCollection<MusicTrack> bulkObservableCollection)
		{
			bulkObservableCollection.ReplaceAll(sorted);
			return true;
		}
		List<MusicTrack> list = sorted.ToList();
		tracks.Clear();
		foreach (MusicTrack item in list)
		{
			tracks.Add(item);
		}
		return true;
	}

	/// <summary>
	/// Sort trace (enabled with MUSICPLAYER_PERFTEST=1): records the scope, the
	/// sort key, the direction and the first few sort keys so the order of every
	/// surface can be verified from the log.
	/// </summary>
	private static void LogSortTrace(string scope, IReadOnlyList<MusicTrack> items, string key, bool descending)
	{
		if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST") != "1") return;
		if (items.Count == 0) return;

		string first = string.Join(",", items.Take(3).Select(t =>
		{
			string value = !string.IsNullOrEmpty(t.Artist) ? t.Artist : t.Title;
			return value.Length > 24 ? value[..24] : value;
		}));

		string effective = EffectiveSortCriterion(key, CollectionForScope(scope));
		LogHelper.LogInfo($"SORT scope={scope} key={key} effective={effective} desc={descending} count={items.Count} first=[{first}]");
	}

	private List<FolderItem> SortFolderItems(List<FolderItem> items) =>
		LibrarySortHelper.SortFolderItems(items, LibrarySortOrder, IsLibrarySortDescending);

	private void SortFolders()
	{
		if (Folders.Count < 2) return;
		var sorted = SortFolderItems(Folders.ToList());
		Folders.ReplaceAll(sorted);
		LogFolderSortTrace(EffectiveSortCriterion(LibrarySortOrder, LibrarySortCollection.Folders));
	}

	private void LogFolderSortTrace(string order)
	{
		if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST") != "1") return;
		LogHelper.LogInfo($"SORT scope=folders key={order} desc={IsLibrarySortDescending} count={Folders.Count}");
	}

	private static void BulkReplace<T>(ObservableCollection<T> target, IList<T> items)
	{
		target.Clear();
		foreach (T item in items)
		{
			target.Add(item);
		}
	}
	private void OpenHiddenFolders()
	{
		LoadHiddenFolders();
		Navigate("hidden_folders");
	}

	private void LoadHiddenFolders()
	{
		HiddenFoldersList.Clear();
		foreach (HiddenFolder hiddenFolder in _db.GetHiddenFolders())
		{
			HiddenFoldersList.Add(hiddenFolder);
		}
	}
	private void AddHiddenFolderDialog()
	{
		OpenFolderDialog openFolderDialog = new OpenFolderDialog
		{
			Title = "Select folder to hide"
		};
		if (openFolderDialog.ShowDialog().GetValueOrDefault())
		{
			_db.AddHiddenFolder(openFolderDialog.FolderName);
			LoadHiddenFolders();
		}
	}
	private void RemoveHiddenFolder(HiddenFolder? h)
	{
		if (h != null)
		{
			_db.RemoveHiddenFolder(h.FolderPath);
			LoadHiddenFolders();
		}
	}
	private void OpenHiddenFiles()
	{
		LoadHiddenTracks();
		Navigate("hidden_files");
	}
	private void LoadHiddenTracks()
	{
		HiddenTracks.Clear();
		foreach (var t in _db.GetHiddenTracks())
			HiddenTracks.Add(t);
	}
	private void RefreshLibraryTabs()
	{
		// The visible set of tracks changed (a track was hidden or restored).
		InvalidateManagedTracksSnapshot();
		try
		{
			// The cards keep their aggregates (track count, total duration, newest
			// year, newest date added) - otherwise the artist grid would lose the
			// information it is sorted by after hiding or restoring a track.
			var artists = _db.GetArtistCards();
			Artists.ReplaceAll(artists);
			OnPropertyChanged(nameof(DisplayedArtists));
		}
		catch { }
		try
		{
			// One pass over the tracks table. The previous implementation asked
			// the database for every album separately and each of those calls read
			// the whole table, so listing the albums cost O(albums x tracks).
			var swAlbums = System.Diagnostics.Stopwatch.StartNew();
			var cards = _db.GetAlbumCards();
			Albums.ReplaceAll(cards);
			OnPropertyChanged(nameof(DisplayedAlbums));
			if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST") == "1")
				LogHelper.LogInfo($"TAB-REFRESH albums={cards.Count} ms={swAlbums.ElapsedMilliseconds}");
		}
		catch { }
		try
		{
			var genres = _db.GetGenreCards();
			Genres.ReplaceAll(genres);
			OnPropertyChanged(nameof(DisplayedGenres));
		}
		catch { }
		try
		{
			OnPropertyChanged(nameof(DisplayedTracks));
		}
		catch { }

		// The rebuilt cards come back in the order of the database, so the sort
		// the user has chosen has to be applied again - otherwise hiding or
		// restoring a track silently resets the order of the tabs.
		ApplyLibrarySortForScope("artists");
		ApplyLibrarySortForScope("albums");
		ApplyLibrarySortForScope("genres");
		_ = LoadFoldersAsync();
	}
	private void HideTrack(MusicTrack? track)
	{
		if (track == null) return;
		// Resolve the canonical persisted row by Id so identity is always the
		// exact clicked track, never a stale/recycled list instance.
		track = _db.GetTrack(track.Id) ?? track;
		bool isCurrent = CurrentTrack != null && (CurrentTrack.Id == track.Id || string.Equals(CurrentTrack.FilePath, track.FilePath, StringComparison.OrdinalIgnoreCase));
		track.IsHidden = true;
		_db.UpdateTrack(track);
		// remove from every visible collection that might contain the track
		void RemoveById(BulkObservableCollection<MusicTrack> col, int id)
		{
			var item = col.FirstOrDefault(t => t.Id == id);
			if (item != null) col.Remove(item);
		}
		RemoveById(Tracks, track.Id);
		RemoveById(ArtistDetailTracks, track.Id);
		RemoveById(AlbumDetailTracks, track.Id);
		RemoveById(GenreDetailTracks, track.Id);
		bool keepInFolderView = KeepHiddenTracksInFolderView;
		if (!keepInFolderView) RemoveById(FolderDetailTracks, track.Id);
		RemoveById(FavoriteTracks, track.Id);
		RemoveById(RecentAddTracks, track.Id);
		RemoveById(RecentPlayTracks, track.Id);
		RemoveById(MostPlayedTracks, track.Id);
		RemoveById(SearchResults, track.Id);
		RemoveById(Queue, track.Id);
		RemoveById(PlaylistDetailTracks, track.Id);
		RefreshPlaylistDetailMeta();
		RemoveById(DuplicateTracks, track.Id);
		RemoveById(DeletedTracks, track.Id);
		RemoveById(FilteredArtists, track.Id);
		RemoveById(FilteredAlbums, track.Id);
		RemoveById(FilteredGenres, track.Id);
		// if not found in main Tracks, fallback to full reload to ensure DB-filtered state
		if (!Tracks.Any(t => t.Id == track.Id))
		{
			// ensure count and stats are refreshed
			OnPropertyChanged(nameof(Tracks));
		}
		else
		{
			// full reload if still present (reference mismatch) - with the same
			// canonical sort as every other surface.
			var snapshot = _db.GetManagedFolderTracks();
			Tracks.ReplaceAll(SortItems(snapshot, LibrarySortCollection.Tracks, LibrarySortOrder, IsLibrarySortDescending));
		}
		// remove from playback queue if present
		try
		{
			var qq = _playback.Engine.Queue.ToList();
			int qi = qq.FindIndex(t => t.Id == track.Id);
			if (qi >= 0)
			{
				_playback.Engine.RemoveFromQueue(qi);
				RefreshQueue();
				SaveQueueState();
			}
		}
		catch { }
		// if the hidden track was currently shown/playing, stop it
		if (isCurrent)
		{
			try { _playback.Engine.Stop(); } catch { }
			CurrentTrack = null;
			IsPlaying = false;
			Position = TimeSpan.Zero;
			Duration = TimeSpan.Zero;
		}
		// if artist/album/genre detail page was showing this track, refresh its stats
		if (CurrentView == "artist_detail" && !string.IsNullOrEmpty(CurrentArtistName))
		{
			LoadArtistDetail(CurrentArtistName);
		}
		else if (CurrentView == "album_detail" && !string.IsNullOrEmpty(CurrentAlbumName))
		{
			try
			{
				var (t, a) = _db.GetAlbumDetail(CurrentAlbumName);
				AlbumDetailTracks.ReplaceAll(t);
			}
			catch { }
		}
		RefreshLibraryTabs();
		UpdateHomeCardCounts();
		ShowHiddenSuccessBar();
		LoadHiddenTracks();
		// Show-hidden ON in a Folders detail: refresh in place so the card
		// immediately renders dimmed (0.45) and non-playable, without a page
		// rebuild or a manual "Refresh metadata".
		if (keepInFolderView) ReloadFolderDetailInPlace();
	}
	private void UnhideTrack(MusicTrack? track)
	{
		if (track == null) return;
		track.IsHidden = false;
		_db.UpdateTrack(track);
		LoadHiddenTracks();
		// Restoring from a Folders view: reload the detail so the row/card
		// rebinds at full opacity instead of staying dimmed. The All Songs
		// → Folders drill reloads its drilled folder the same way.
		if (IsAllSongsFoldersTabActive && _allSongsFolderPath is { Length: > 0 } drilledPath)
			LoadFolderDetail(drilledPath);
		else if (string.Equals(CurrentView, "folder_detail", StringComparison.OrdinalIgnoreCase)
			&& FolderBreadcrumbs.LastOrDefault()?.Path is { Length: > 0 } currentPath)
			LoadFolderDetail(currentPath);
		// add back to main library and keep it sorted
		if (!Tracks.Any(t => t.Id == track.Id))
		{
			Tracks.Add(track);
			SortCollection(Tracks, LibrarySortCollection.Tracks);
		}
		RefreshLibraryTabs();
		UpdateHomeCardCounts();
		OnPropertyChanged(nameof(HiddenTracks));
		ShowStatusBar("Restored from Hidden Files", 2400);
	}
	private void UnhideAllTracks()
	{
		var hidden = _db.GetHiddenTracks();
		if (hidden.Count == 0) return;
		foreach (var t in hidden)
		{
			t.IsHidden = false;
			_db.UpdateTrack(t);
			if (!Tracks.Any(x => x.Id == t.Id))
				Tracks.Add(t);
		}
		SortCollection(Tracks, LibrarySortCollection.Tracks);
		LoadHiddenTracks();
		RefreshLibraryTabs();
		UpdateHomeCardCounts();
		OnPropertyChanged(nameof(HiddenTracks));
		ShowStatusBar("Restored from Hidden Files", 2400);
	}

	private void AddHiddenFilesDialog()
	{
		var dlg = new Microsoft.Win32.OpenFileDialog
		{
			Title = "Select audio files to hide",
			Filter = "Audio files|*.mp3;*.flac;*.wav;*.m4a;*.aac;*.ogg;*.wma|All files|*.*",
			Multiselect = true
		};
		if (dlg.ShowDialog().GetValueOrDefault())
		{
			int hiddenCount = 0;
			var hiddenIds = new List<int>();
			foreach (var path in dlg.FileNames)
			{
				// Canonical hide-by-path: updates the existing row (normalized
				// path match) instead of ever inserting a duplicate; files
				// outside the library are ignored without creating a row.
				if (_db.HideTrackByPath(path))
				{
					var t = _db.GetTrackByPath(path);
					if (t != null) hiddenIds.Add(t.Id);
					hiddenCount++;
				}
			}
			if (hiddenCount > 0)
			{
				// Remove by Id (the dialog resolves fresh DB instances, so
				// reference-based removal would leave stale rows visible).
				foreach (var col in new[] { Tracks, FavoriteTracks, RecentAddTracks, RecentPlayTracks, MostPlayedTracks, SearchResults })
				{
					foreach (int id in hiddenIds)
					{
						var item = col.FirstOrDefault(x => x.Id == id);
						if (item != null) col.Remove(item);
					}
				}
				RefreshLibraryTabs();
				UpdateHomeCardCounts();
				LoadHiddenTracks();
				ShowHiddenSuccessBar();
			}
		}
	}
	private void OpenScanSettings()
	{
		ScanFolderList.Clear();
		string[] array = _settings.ScanFolders.Split(';', StringSplitOptions.RemoveEmptyEntries);
		if (array.Length == 0)
		{
			array = new string[1] { Environment.GetFolderPath(Environment.SpecialFolder.MyMusic) };
		}
		string[] array2 = array;
		foreach (string item in array2)
		{
			ScanFolderList.Add(item);
		}
		Navigate("scan_settings");
	}
	private void AddScanFolderDialog()
	{
		OpenFolderDialog openFolderDialog = new OpenFolderDialog
		{
			Title = "Select scan folder"
		};
		if (openFolderDialog.ShowDialog().GetValueOrDefault())
		{
			ScanFolderList.Add(openFolderDialog.FolderName);
			_settings.ScanFolders = string.Join(";", ScanFolderList);
		}
	}
	private void RemoveScanFolder(string? f)
	{
		if (f != null)
		{
			ScanFolderList.Remove(f);
			_settings.ScanFolders = string.Join(";", ScanFolderList);
		}
	}
	private async Task OpenDuplicateFinderAsync()
	{
		IEnumerable<IGrouping<string, MusicTrack>> source = from t in await Task.Run(() => _db.GetAllTracks())
			group t by t.Title?.Trim().ToLowerInvariant() + "|" + t.Artist?.Trim().ToLowerInvariant() into g
			where g.Count() > 1
			select g;
		List<MusicTrack> dupes = source.SelectMany((IGrouping<string, MusicTrack> g) => g).ToList();
		await DispatchAsync(delegate
		{
			DuplicateTracks.ReplaceAll(dupes);
		});
		Navigate("duplicate_finder");
	}
	private void DeleteDuplicate(MusicTrack? t)
	{
		if (t != null)
		{
			_db.DeleteTrack(t.Id);
			DuplicateTracks.Remove(t);
			LoadLibraryFull();
		}
	}
	private async Task OpenDeletedMusicAsync()
	{
		List<MusicTrack> tracks = await Task.Run(() => (from tr in _db.GetAllTracks()
			where !System.IO.File.Exists(tr.FilePath)
			select tr).ToList());
		await DispatchAsync(delegate
		{
			DeletedTracks.ReplaceAll(tracks);
		});
		Navigate("deleted_music");
	}
	private void RemoveDeletedTrack(MusicTrack? t)
	{
		if (t != null)
		{
			_db.DeleteTrack(t.Id);
			DeletedTracks.Remove(t);
		}
	}
	private void ClearAllDeleted()
	{
		foreach (MusicTrack item in DeletedTracks.ToList())
		{
			_db.DeleteTrack(item.Id);
		}
		DeletedTracks.Clear();
		LoadLibraryFull();
	}
	private async Task OpenMusicSelectAsync()
	{
		List<MusicTrack> tracks = await Task.Run(() => _db.GetAllTracks().Take(500).ToList());
		await DispatchAsync(delegate
		{
			MusicSelectList.ReplaceAll(tracks);
		});
		Navigate("music_select");
	}
	private async Task OpenMusicSetEditAsync()
	{
		if (CurrentPlaylist == null)
		{
			Navigate("music_set_edit");
			return;
		}
		List<MusicTrack> tracks = await Task.Run(() => _db.GetPlaylistTracks(CurrentPlaylist.Id).ToList());
		await DispatchAsync(delegate
		{
			PlaylistEditTracks.ReplaceAll(tracks);
		});
		Navigate("music_set_edit");
	}
	private void OpenPlaylistEdit()
	{
		LoadPlaylists();
		Navigate("playlist_edit");
	}
	private void MovePlaylistUp(PlaylistViewModel? p)
	{
		if (p == null)
		{
			return;
		}
		int num = Playlists.IndexOf(p);
		if (num <= 0)
		{
			return;
		}
		Playlists.Move(num, num - 1);
		for (int i = 0; i < Playlists.Count; i++)
		{
			Playlists[i].Model.SortOrder = i;
		}
		foreach (PlaylistViewModel playlist in Playlists)
		{
			_db.UpdatePlaylist(playlist.Model);
		}
	}
	private void MovePlaylistDown(PlaylistViewModel? p)
	{
		if (p == null)
		{
			return;
		}
		int num = Playlists.IndexOf(p);
		if (num < 0 || num >= Playlists.Count - 1)
		{
			return;
		}
		Playlists.Move(num, num + 1);
		for (int i = 0; i < Playlists.Count; i++)
		{
			Playlists[i].Model.SortOrder = i;
		}
		foreach (PlaylistViewModel playlist in Playlists)
		{
			_db.UpdatePlaylist(playlist.Model);
		}
	}
	private void OpenPlaylistSelect()
	{
		if (ShowFullPlayer)
		{
			ShowFullPlayer = false;
		}
		PlaylistSelectList.ReplaceAll(Playlists);
		if (AddToPlaylistRequested != null)
		{
			AddToPlaylistViaOverlay = true;
			AddToPlaylistRequested();
			return;
		}
		Navigate("playlist_select");
	}

	private void CompleteAddToPlaylist()
	{
		if (AddToPlaylistViaOverlay)
		{
			AddToPlaylistViaOverlay = false;
			AddToPlaylistCompleted?.Invoke();
		}
		else
		{
			GoBack();
		}
	}
	private void SelectPlaylistForAdd(PlaylistViewModel? p)
	{
		if (p == null) return;

		if (PendingTracksToAdd != null && PendingTracksToAdd.Count > 0)
		{
			var existing = _db.GetPlaylistTracks(p.Id);
			var existingIds = new HashSet<int>(existing.Select(t => t.Id));
			int count = existing.Count;
			int added = 0;
			foreach (var track in PendingTracksToAdd)
			{
				if (!existingIds.Add(track.Id)) continue;
				_db.AddTrackToPlaylist(p.Id, track.Id, count++);
				added++;
			}
			LoadPlaylists();
			ShowStatusBar(added > 0 ? $"Added {added} tracks to '{p.Name}'" : $"'{p.Name}' already contains those tracks");
			PendingTracksToAdd = null;
			CompleteAddToPlaylist();
		}
		else
		{
			var track = BottomSheetTrack ?? CurrentTrack;
			if (track != null)
			{
				var existing = _db.GetPlaylistTracks(p.Id);
				if (existing.Any(t => t.Id == track.Id))
				{
					ShowStatusBar($"'{track.Title}' is already in '{p.Name}'");
				}
				else
				{
					_db.AddTrackToPlaylist(p.Id, track.Id, existing.Count);
					LoadPlaylists();
					ShowStatusBar($"Added '{track.Title}' to '{p.Name}'");
				}
				CompleteAddToPlaylist();
			}
		}
	}
	private void DeletePlaylist(PlaylistViewModel? p)
	{
		if (p != null && MessageBox.Show("Delete playlist '" + p.Name + "'?", "Confirm", MessageBoxButton.YesNo, MessageBoxImage.Exclamation) == MessageBoxResult.Yes)
		{
			_db.DeletePlaylist(p.Id);
			LoadPlaylists();
		}
	}
	private void RenamePlaylist((PlaylistViewModel vm, string newName) item)
	{
		if (item.vm != null && !string.IsNullOrWhiteSpace(item.newName))
		{
			string normalizedName = item.newName.Trim();
			if (_db.GetAllPlaylists().Any(playlist =>
				playlist.Id != item.vm.Id &&
				string.Equals(playlist.Name.Trim(), normalizedName, StringComparison.OrdinalIgnoreCase)))
			{
				ShowStatusBar("Playlist name already exists");
				return;
			}

			item.vm.Name = normalizedName;
			item.vm.Model.DateModified = DateTime.Now.ToBinary();
			_db.UpdatePlaylist(item.vm.Model);
			LoadPlaylists();
		}
	}
	private void OpenEditTags(MusicTrack? t)
	{
		MusicTrack musicTrack = t ?? CurrentTrack;
		if (musicTrack != null)
		{
			EditingTrack = musicTrack;
			EditTitle = musicTrack.Title;
			EditArtist = musicTrack.Artist;
			EditAlbum = musicTrack.Album;
			Navigate("edit_tags");
		}
	}
	private void SaveEditTags()
	{
		if (EditingTrack != null)
		{
			EditingTrack.Title = EditTitle;
			EditingTrack.Artist = EditArtist;
			EditingTrack.Album = EditAlbum;
			_db.UpdateTrack(EditingTrack);
			try
			{
				TagLib.File file = TagLib.File.Create(EditingTrack.FilePath);
				file.Tag.Title = EditTitle;
				file.Tag.Performers = new string[1] { EditArtist };
				file.Tag.Album = EditAlbum;
				file.Save();
			}
			catch
			{
			}
			LoadLibrary();
			GoBack();
		}
	}
	private void OpenBatchEdit()
	{
		Navigate("batch_edit");
	}
	private void BatchSetArtist(string? a)
	{
		if (string.IsNullOrWhiteSpace(a))
		{
			return;
		}
		foreach (MusicTrack item in ((SearchResults.Count > 0) ? SearchResults : Tracks).Take(100).ToList())
		{
			item.Artist = a;
			_db.UpdateTrack(item);
			try
			{
				TagLib.File file = TagLib.File.Create(item.FilePath);
				file.Tag.Performers = new string[1] { a };
				file.Save();
			}
			catch
			{
			}
		}
		LoadLibrary();
	}
	private void OpenAlbumGetter()
	{
		AlbumSearchQuery = CurrentTrack?.Album ?? "";
		AlbumArtStatus = "Enter album name and search";
		Navigate("album_getter");
	}
	private void SearchAlbumArt()
	{
		AlbumArtStatus = (string.IsNullOrWhiteSpace(AlbumSearchQuery) ? "Enter keyword" : $"Searching online for '{AlbumSearchQuery}' - open browser: https://www.google.com/search?q={Uri.EscapeDataString(AlbumSearchQuery)}+album+art");
	}
	private void OpenAlbumSave()
	{
		AlbumArtStatus = "Album art will be saved to track file and cache";
		Navigate("album_save");
	}
	private void SaveAlbumArt()
	{
		if (CurrentTrack == null)
		{
			return;
		}
		try
		{
			OpenFileDialog openFileDialog = new OpenFileDialog
			{
				Filter = "Images|*.jpg;*.png;*.webp"
			};
			if (openFileDialog.ShowDialog().GetValueOrDefault())
			{
				TagLib.File file = TagLib.File.Create(CurrentTrack.FilePath);
				Tag tag = file.Tag;
				IPicture[] pictures = new Picture[1]
				{
					new Picture(openFileDialog.FileName)
				};
				tag.Pictures = pictures;
				file.Save();
				AlbumArtStatus = "Saved: " + openFileDialog.FileName;
			}
		}
		catch (Exception ex)
		{
			AlbumArtStatus = "Failed: " + ex.Message;
		}
	}
	private void OpenAudioEditor()
	{
		Navigate("audio_editor");
	}
	private void OpenLrcEdit()
	{
		LrcEditShowValidation = false;
		_lrcEditAutoCreated = false;
		_lrcEditPath = string.Empty;
		if (CurrentTrack == null || string.IsNullOrEmpty(CurrentTrack.FilePath))
		{
			return;
		}
		_lrcEditPath = Path.ChangeExtension(CurrentTrack.FilePath, ".lrc");
		OnPropertyChanged("LrcEditPath");
		try
		{
			(string text, bool created) = _lyricsFiles.OpenForEditing(_lrcEditPath);
			LrcEditText = text;
			_lrcEditAutoCreated = created;
		}
		catch (IOException ex)
		{
			_logger.LogWarning(ex, "Unable to open lyrics file for {TrackPath}", CurrentTrack.FilePath);
			LrcEditText = string.Empty;
			_lrcEditAutoCreated = false;
			ShowStatusBar("Unable to open lyrics file", 3000);
		}
		catch (UnauthorizedAccessException ex)
		{
			_logger.LogWarning(ex, "Unable to open lyrics file for {TrackPath}", CurrentTrack.FilePath);
			LrcEditText = string.Empty;
			_lrcEditAutoCreated = false;
			ShowStatusBar("Unable to open lyrics file", 3000);
		}
		// Stay on the current route (FullPlayer stays open behind the modal).
		ShowLrcEditOverlay = true;
	}
	private void SaveLrcEdit()
	{
		if (_lyricsFiles.IsEmpty(LrcEditText))
		{
			LrcEditShowValidation = true;
			return;
		}
		LrcEditShowValidation = false;
		try
		{
			if (!string.IsNullOrEmpty(_lrcEditPath))
			{
				_lyricsFiles.Save(_lrcEditPath, LrcEditText);
			}
		}
		catch (IOException ex)
		{
			_logger.LogWarning(ex, "Unable to save lyrics file {LyricsPath}", _lrcEditPath);
			ShowStatusBar("Unable to save lyrics file", 3000);
			return;
		}
		catch (UnauthorizedAccessException ex)
		{
			_logger.LogWarning(ex, "Unable to save lyrics file {LyricsPath}", _lrcEditPath);
			ShowStatusBar("Unable to save lyrics file", 3000);
			return;
		}
		LoadLyrics(CurrentTrack);
		ShowLrcEditOverlay = false;
		CleanupLrcEditIfEmpty();
	}

	internal void CleanupLrcEditIfEmpty()
	{
		if (_lrcEditAutoCreated && !string.IsNullOrEmpty(_lrcEditPath))
		{
			try
			{
				_lyricsFiles.DeleteEmptyDraft(_lrcEditPath, LrcEditText, wasCreatedByEditor: true);
			}
			catch (IOException ex)
			{
				_logger.LogWarning(ex, "Unable to delete empty lyrics draft {LyricsPath}", _lrcEditPath);
				ShowStatusBar("Unable to remove empty lyrics draft", 3000);
			}
			catch (UnauthorizedAccessException ex)
			{
				_logger.LogWarning(ex, "Unable to delete empty lyrics draft {LyricsPath}", _lrcEditPath);
				ShowStatusBar("Unable to remove empty lyrics draft", 3000);
			}
		}
		_lrcEditAutoCreated = false;
		LrcEditText = string.Empty;
		LrcEditShowValidation = false;
	}
	private void OpenSleepTimer()
	{
		Navigate("sleep_timer");
	}
	private void SetSleepTimer(string? mins)
	{
		if (mins == null) return;
		// normalize: "close" / "0" => cancel
		if (mins == "0" || mins.Equals("close", StringComparison.OrdinalIgnoreCase))
		{
			CancelSleepTimer();
			return;
		}
		int result;
		if (mins.Equals("manual", StringComparison.OrdinalIgnoreCase))
		{
			_isManualSleepTimer = true;
			result = SleepTimerManualMinutes;
		}
		else if (!int.TryParse(mins, out result) || result <= 0)
		{
			return;
		}
		else
		{
			_isManualSleepTimer = false;
		}
		if (result < 1) result = 1;
		if (result > 999) result = 999;
		if (_sleepTimerEndTime is not null && SleepTimerSelectedMinutes == result) return;
		StartSleepTimer(result);
	}
	private void StartSleepTimer(int minutes)
	{
		if (_uiOps.IsStopping) return;
		CancellationTokenSource? previous = _sleepTimerCts;
		_sleepTimerCts = null;
		try { previous?.Cancel(); } catch (ObjectDisposedException) { }
		try { previous?.Dispose(); } catch (ObjectDisposedException) { }
		_sleepTimerCts = CancellationTokenSource.CreateLinkedTokenSource(_uiOps.Token);
		var token = _sleepTimerCts.Token;
		SleepTimerSelectedMinutes = minutes;
		OnPropertyChanged(nameof(IsManualSleepTimerActive));
		OnPropertyChanged(nameof(SleepTimerPresetMinutes));
		_sleepTimerWaitingForTrackEnd = false;
		_sleepTimerEndTime = DateTime.Now.AddMinutes(minutes);
		StartSleepTimerTicker();
		_ = RunSleepTimerAsync(minutes, token);
		SleepTimerRemainingText = FormatSleepTimerRemaining(TimeSpan.FromMinutes(minutes));
		SleepTimerStatus = string.Empty;
		// No transient "Sleep timer set for X min" toast: the pinned live
		// countdown pill is itself the confirmation and updates in place.
		// Transient toasts are reserved for cancel/finish (see below).
	}
	private async Task RunSleepTimerAsync(int minutes, CancellationToken token)
	{
		using var operation = _uiOps.TryBegin("SleepTimer");
		if (operation == null) return;
		try
		{
			await Task.Delay(TimeSpan.FromMinutes(minutes), token);
			await HandleSleepTimerElapsedAsync(token);
		}
		catch (OperationCanceledException)
		{
			// Timer was cancelled or replaced
		}
		catch (Exception ex)
		{
			System.Diagnostics.Debug.WriteLine($"SleepTimer error: {ex.Message}");
		}
	}
	private void CancelSleepTimer()
	{
		CancellationTokenSource? cts = _sleepTimerCts;
		_sleepTimerCts = null;
		try { cts?.Cancel(); } catch (ObjectDisposedException) { }
		try { cts?.Dispose(); } catch (ObjectDisposedException) { }
		_sleepTimerTicker?.Stop();
		_sleepTimerEndTime = null;
		_sleepTimerWaitingForTrackEnd = false;
		try { _playback.Engine.SuppressNextAutoAdvance = false; } catch { }
		_isManualSleepTimer = false;
		SleepTimerSelectedMinutes = 0;
		SleepTimerRemainingText = string.Empty;
		SleepTimerStatus = string.Empty;
		OnPropertyChanged(nameof(IsManualSleepTimerActive));
		OnPropertyChanged(nameof(SleepTimerPresetMinutes));
		ShowStatusBar("Sleep timer cancelled", 2000);
	}
	private void StartSleepTimerTicker()
	{
		_sleepTimerTicker?.Stop();
		_sleepTimerTicker = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
		_sleepTimerTicker.Tick += (s, e) =>
		{
			if (_sleepTimerEndTime == null)
			{
				SleepTimerStatus = string.Empty;
				_sleepTimerTicker?.Stop();
				return;
			}
			var rem = _sleepTimerEndTime.Value - DateTime.Now;
			if (rem <= TimeSpan.Zero)
			{
				SleepTimerRemainingText = string.Empty;
				SleepTimerStatus = _sleepTimerWaitingForTrackEnd
					? "Waiting for current track to finish..."
					: "Finishing…";
				return;
			}
			SleepTimerRemainingText = FormatSleepTimerRemaining(rem);
			// Normal countdown lives only in SleepTimerRemainingText (toast);
			// SleepTimerStatus is reserved for transient states (waiting/finished).
		};
		_sleepTimerTicker.Start();
	}
	private async Task HandleSleepTimerElapsedAsync(CancellationToken token)
	{
		if (token.IsCancellationRequested) return;

		bool exitOnEnd = string.Equals(SleepTimerAfterAction, "Exit", StringComparison.OrdinalIgnoreCase);

		if (SleepTimerPlayToEnd && _playback.Engine.IsPlaying)
		{
			// Play-to-end while playing: wait for the current track to finish
			// naturally. SuppressNextAutoAdvance makes the engine pause at
			// track end instead of advancing; poll until playback stops.
			_sleepTimerWaitingForTrackEnd = true;
			try { _playback.Engine.SuppressNextAutoAdvance = true; } catch { }
			Dispatch(() => SleepTimerStatus = "Waiting for current track to finish...");
			try
			{
				while (!token.IsCancellationRequested && _sleepTimerWaitingForTrackEnd && _playback.Engine.IsPlaying)
					await Task.Delay(250, token);
			}
			catch (OperationCanceledException) { return; }
			_sleepTimerWaitingForTrackEnd = false;
			try { _playback.Engine.SuppressNextAutoAdvance = false; } catch { }
		}
		// Nothing playing / already paused: fall through immediately — never
		// hang waiting for a track end that cannot happen.

		if (token.IsCancellationRequested) return;

		bool alreadyPaused = !_playback.Engine.IsPlaying;
		Dispatch(() =>
		{
			try { _playback.Engine.Pause(); } catch { }
			_sleepTimerTicker?.Stop();
			_sleepTimerEndTime = null;
			_isManualSleepTimer = false;
			SleepTimerSelectedMinutes = 0;
			SleepTimerRemainingText = string.Empty;
			try { App.AllowSleep(); } catch { }
			if (exitOnEnd)
			{
				SleepTimerStatus = "Sleep timer finished — exiting";
				ShowStatusBar("Sleep timer finished — exiting", 2000);
			}
			else if (alreadyPaused)
			{
				SleepTimerStatus = "Sleep timer ended — playback is already paused";
				ShowStatusBar("Sleep timer ended — playback is already paused", 3000);
			}
			else
			{
				SleepTimerStatus = "Sleep timer finished";
				ShowStatusBar("Sleep timer finished", 2000);
			}
			OnPropertyChanged(nameof(IsManualSleepTimerActive));
			OnPropertyChanged(nameof(SleepTimerPresetMinutes));
		});

		if (!exitOnEnd) return;
		try
		{
			await Task.Delay(900, token);
		}
		catch (OperationCanceledException)
		{
			return;
		}

		if (token.IsCancellationRequested) return;
		Dispatch(() =>
		{
			try { System.Windows.Application.Current.Shutdown(); } catch { }
		});
	}
	private void OpenTrackInfo(MusicTrack? track)
	{
		MusicTrack musicTrack = track ?? BottomSheetTrack ?? CurrentTrack;
		if (musicTrack != null)
		{
			BottomSheetTrack = musicTrack;
			ShowTrackInfo = true;
		}
	}
	private void CloseTrackInfo()
	{
		ShowTrackInfo = false;
	}
	private void ToggleSortMenu()
	{
		ShowSortMenu = !ShowSortMenu;
	}

	/// <summary>Opens the sort panel from the overflow menu (the two menus never stack).</summary>
	private void OpenSortMenu()
	{
		ShowSortMenu = true;
	}

	/// <summary>
	/// Picks a sort criterion, or reverses the current one when the active
	/// criterion is picked again - the usual behaviour of a sortable list.
	/// </summary>
	private void SelectSortOption(string? sortKey)
	{
		if (string.IsNullOrEmpty(sortKey)) return;

		if (sortKey == "reverse")
		{
			// Legacy entry point: flip the direction of the active criterion.
			SetLibrarySortDescending(!IsLibrarySortDescending);
		}
		else if (string.Equals(sortKey, LibrarySortOrder, StringComparison.OrdinalIgnoreCase))
		{
			// Same criterion again -> reverse that criterion.
			SetLibrarySortDescending(!IsLibrarySortDescending);
		}
		else
		{
			// A new criterion starts with its own (remembered) direction.
			LibrarySortOrder = sortKey;
			_settings.LibraryOrder = sortKey;
			OnPropertyChanged("IsLibrarySortDescending");
			OnPropertyChanged(nameof(SortDirectionGlyph));
		}

		BumpLibrarySortVersion();
		ApplyLibrarySort();
		ShowSortMenu = false;
	}

	private void SetLibrarySortDescending(bool descending)
	{
		IsLibrarySortDescending = descending;
		_db.SetSetting("pref_library_sort_descending", descending.ToString());
	}

	/// <summary>
	/// Reads the stored sort direction and migrates the old model.
	///
	/// The old model used the flag as "reverse the natural order" and treated
	/// date added / duration / size / year as descending by default. The current
	/// model uses the flag as the direction itself, so those criteria have to be
	/// inverted once - the marker setting makes sure that happens exactly once.
	/// </summary>
	private bool ResolveStoredSortDirection()
	{
		bool stored = _db.GetSettingBool("pref_library_sort_descending");
		string storedOrder = (_settings.LibraryOrder ?? string.Empty).Trim().ToLowerInvariant();

		if (_db.GetSetting("pref_library_sort_model") == "v2")
		{
			return stored;
		}

		// Migration of the old model (one global "reverse" flag, where
		// date added / duration / size / year were descending by default).
		bool migrated = storedOrder switch
		{
			"title_za" => true,
			"title_az" => false,
			"date_added" or "duration" or "size" or "year" => !stored,
			_ => stored,
		};

		_db.SetSetting("pref_library_sort_model", "v2");
		_db.SetSetting("pref_library_sort_descending", migrated.ToString());
		return migrated;
	}

	/// <summary>
	/// The direction a criterion starts with: ascending for everything except
	/// "date added", where the newest entry first is what people expect.
	/// </summary>
	internal static bool DefaultSortDirection(string? criterion) =>
		LibrarySortHelper.DefaultSortDirection(criterion);

	internal static string NormalizeSortCriterion(string? criterion) =>
		LibrarySortHelper.NormalizeSortCriterion(criterion);
	private async Task RefreshMetadataAsync()
	{
		if (_scanner.IsScanning)
		{
			ShowStatusBar("Scan already in progress...", 2000);
			return;
		}

		ShowStatusBarLoading("Refreshing metadata, please wait…");

		try
		{
			InvalidateManagedTracksSnapshot();
			List<MusicTrack> tracksBeforeRefresh = await GetManagedTracksSnapshotAsync();
			Dictionary<int, HashSet<int>> playlistTrackMembership = await Task.Run(SnapshotPlaylistTrackMembership);
			var (added, updated, removed) = await _scanner.RefreshAndSyncLibraryAsync(forceMetadataRefresh: true);
			InvalidateManagedTracksSnapshot();
			List<MusicTrack> activeTracks = await GetManagedTracksSnapshotAsync();
			HashSet<string> activePaths = BuildActiveTrackPathSet(activeTracks);
			HashSet<int> activeTrackIds = activeTracks.Select(track => track.Id).ToHashSet();
			HashSet<int> removedTrackIds = FindRemovedTrackIds(tracksBeforeRefresh, activePaths, activeTrackIds);

			bool playlistCleanupFailed = false;
			try
			{
				await Task.Run(() => PurgePlaylistTrackReferences(removedTrackIds, playlistTrackMembership));
			}
			catch (Exception exception)
			{
				playlistCleanupFailed = true;
				_logger.LogError(exception, "Failed to purge stale tracks from playlists after metadata refresh");
			}

			await DispatchAsync(() => PurgeInactiveTrackReferences(activePaths, removedTrackIds));
			await DispatchAsync(delegate
			{
				LoadLibraryFull();
				UpdateHomeCardCounts();
			});

			if (playlistCleanupFailed)
			{
				ShowStatusBar("Metadata refreshed, but some playlist entries could not be cleaned", 5000);
			}
			else if (added > 0 && removed > 0)
			{
				ShowStatusBar($"Metadata refreshed: {added} new added, {removed} removed", 3500);
			}
			else if (added > 0)
			{
				ShowStatusBar($"Metadata refreshed: {added} new track(s) added", 3500);
			}
			else if (updated > 0)
			{
				ShowStatusBar($"Metadata refreshed: {updated} track(s) updated", 3500);
			}
			else if (removed > 0)
			{
				ShowStatusBar($"Metadata refreshed: {removed} missing track(s) removed", 3500);
			}
			else
			{
				ShowStatusBar("Metadata refreshed: Library is up to date", 3000);
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to refresh metadata");
			ShowStatusBar("Failed to refresh metadata", 3000);
		}
	}
	private void ToggleSongsSection()
	{
		IsSongsSectionCollapsed = !IsSongsSectionCollapsed;
	}
	private void ToggleTrackFavorite(MusicTrack? track)
	{
		MusicTrack musicTrack = track ?? BottomSheetTrack ?? CurrentTrack;
		if (musicTrack != null)
		{
			_db.ToggleFavorite(musicTrack.Id);
			musicTrack.IsFavorite = !musicTrack.IsFavorite;
			ShowStatusBar(musicTrack.IsFavorite ? "Added to Favorites" : "Removed from Favorites", 2400);
			if (CurrentTrack != null && CurrentTrack.Id == musicTrack.Id)
			{
				CurrentTrack.IsFavorite = musicTrack.IsFavorite;
				IsFavorite = musicTrack.IsFavorite;
			}
			UpdateHomeCardCounts();
			if (CurrentView == "favorites")
			{
				LoadFavoriteTracks();
			}
		}
	}
	private void PlayNext(MusicTrack? track)
	{
		MusicTrack musicTrack = track ?? BottomSheetTrack ?? MoreOptionsContextTrack;
		if (musicTrack != null)
		{
			_playback.Engine.InsertNext(musicTrack);
			RefreshQueue();
			SaveQueueState();
			UpdateQueueSummary();
			ShowStatusBar($"Next up: {musicTrack.Title}", 2500);
		}
	}
	private void Enqueue(MusicTrack? track)
	{
		MusicTrack musicTrack = track ?? BottomSheetTrack ?? MoreOptionsContextTrack;
		if (musicTrack != null)
		{
			_playback.Engine.AddToQueue(musicTrack);
			RefreshQueue();
			SaveQueueState();
			UpdateQueueSummary();
			ShowStatusBar($"Added to queue: {musicTrack.Title}", 2500);
		}
	}
	private void SetRingtone(MusicTrack? track)
	{
		MusicTrack musicTrack = track ?? BottomSheetTrack;
		if (musicTrack == null)
		{
			return;
		}
		MessageBox.Show("Ringtone: " + musicTrack.Title + " (Windows: opening file in Explorer)", "Ringtone", MessageBoxButton.OK, MessageBoxImage.Asterisk);
		try
		{
			Process.Start("explorer.exe", "/select, \"" + musicTrack.FilePath + "\"");
		}
		catch
		{
		}
	}
	private void TrimAudio(MusicTrack? track)
	{
		MusicTrack musicTrack = track ?? BottomSheetTrack;
		if (musicTrack != null)
		{
			EditingTrack = musicTrack;
			OpenAudioEditor();
		}
	}
	private void ShareTrack(MusicTrack? track)
	{
		MusicTrack musicTrack = track ?? BottomSheetTrack;
		if (musicTrack == null)
		{
			return;
		}
		try
		{
			Process.Start("explorer.exe", "/select, \"" + musicTrack.FilePath + "\"");
		}
		catch
		{
		}
	}
	private void DeleteTrackFromLibrary(MusicTrack? track)
	{
		MusicTrack musicTrack = track ?? BottomSheetTrack;
		if (musicTrack != null)
		{
			if (MessageBox.Show("Delete '" + musicTrack.Title + "' from library?", "Confirm", MessageBoxButton.YesNo, MessageBoxImage.Exclamation) == MessageBoxResult.Yes)
			{
				_db.DeleteTrack(musicTrack.Id);
				LoadLibrary();
			}
		}
	}
	private async Task OpenLyricListAsync()
	{
		List<string> files = await Task.Run(() => (from tr in _db.GetAllTracks()
			select Path.ChangeExtension(tr.FilePath, ".lrc")).Where(System.IO.File.Exists).Distinct().Take(200)
			.ToList());
		await DispatchAsync(delegate
		{
			LrcLocalFiles.ReplaceAll(files);
		});
		Navigate("lyric_list");
	}
	private void BindLyricFile(string? lrcPath)
	{
		if (CurrentTrack != null && lrcPath != null && System.IO.File.Exists(lrcPath))
		{
			_db.SaveLyricBinding(new LyricBinding
			{
				TrackPath = CurrentTrack.FilePath,
				LyricPath = lrcPath
			});
			LoadLyrics(CurrentTrack);
			MessageBox.Show("Lyric bound: " + lrcPath, "Lyrics");
		}
	}
	private void OpenStatusBarLyrics()
	{
		Navigate("status_bar_lyrics");
	}
	private void OpenThemeGallery()
	{
		// Warm the current wallpaper's editor-size decode in the background: the
		// editor's first paint needs it, and this avoids a cold synchronous decode
		// inside the entry window. Fire-and-forget, cached, bounded (one file).
		string wp = BackgroundImagePath;
		Task.Run(() =>
		{
			try
			{
				if (!string.IsNullOrWhiteSpace(wp))
					Converters.WallpaperThumbnailConverter.GetThumbnail(wp, 700);
			}
			catch { }
		});
		Navigate("theme");
	}
	private void ApplyTheme(string? t)
	{
		if (t != null)
		{
			SelectedTheme = t;
			_db.SetSetting("app_theme", t);
			MessageBox.Show("Theme '" + t + "' applied (persisted for next launch)", "Theme", MessageBoxButton.OK, MessageBoxImage.Asterisk);
		}
	}
	private void OpenThemeEditor()
	{
		ThemeEditWallpaperPath = string.IsNullOrEmpty(BackgroundImagePath)
			? WallpaperCatalog.FindById(WallpaperCatalog.DefaultId)?.ResourceUri ?? "pack://application:,,,/wallpaper/defaut/bg_005.png"
			: BackgroundImagePath;
		ThemeEditBlur = WallpaperBlur;
		ThemeEditAlpha = WallpaperAlpha;
		Navigate("theme_edit");
	}

	private void ChooseThemePicture()
	{
		try
		{
			var dlg = new Microsoft.Win32.OpenFileDialog
			{
				Title = "Select Wallpaper Picture",
				Filter = "Image Files (*.jpg;*.jpeg;*.png;*.webp;*.bmp)|*.jpg;*.jpeg;*.png;*.webp;*.bmp|All Files (*.*)|*.*",
				CheckFileExists = true
			};
			if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FileName))
			{
				ThemeEditWallpaperPath = dlg.FileName;
			}
		}
		catch (Exception ex)
		{
			System.Diagnostics.Debug.WriteLine($"[ThemeEditor] Failed to select image: {ex.Message}");
		}
	}

	private void ResetThemeEdit()
	{
		ThemeEditBlur = 0.0;
		ThemeEditAlpha = 51.0;
	}

	private void SaveThemeEdit() => _ = SaveThemeEditAsync();

	private async Task SaveThemeEditAsync()
	{
		long gen = 0;
		System.Threading.Tasks.TaskCompletionSource<bool>? tcs = null;
		try
		{
			// Ignore repeated Apply while an operation is already running.
			lock (_themeApplyTcsLock)
			{
				if (_themeApplyTcs != null) return;
			}

			// Selection guard: saving an unchanged theme exits the editor
			// without re-applying or firing a duplicate toast.
			if (string.IsNullOrEmpty(ThemeEditWallpaperPath)
				&& ThemeEditBlur == _wallpaperBlur && ThemeEditAlpha == _wallpaperAlpha)
			{
				ExitThemeEditorToTheme();
				return;
			}

			try { _previewCts?.Cancel(); } catch { }

			gen = ++_themeApplyGeneration;
			IsThemeCommitting = true;
			OnPropertyChanged(nameof(IsThemeCommitting));

			if (!string.IsNullOrEmpty(ThemeEditWallpaperPath))
			{
				_backgroundImagePath = ThemeEditWallpaperPath;
				_db.SetSetting("app_wallpaper", _backgroundImagePath);
			}
			_wallpaperBlur = ThemeEditBlur;
			_wallpaperAlpha = ThemeEditAlpha;
			_db.SetSetting("app_wallpaper_blur", _wallpaperBlur.ToString(System.Globalization.CultureInfo.InvariantCulture));
			_db.SetSetting("app_wallpaper_alpha", _wallpaperAlpha.ToString(System.Globalization.CultureInfo.InvariantCulture));

			OnPropertyChanged(nameof(BackgroundImagePath));
			OnPropertyChanged(nameof(WallpaperBlur));
			OnPropertyChanged(nameof(WallpaperAlpha));
			OnPropertyChanged(nameof(WallpaperAlphaOpacity));

			ShowStatusBarLoading("Applying theme...");

			tcs = new System.Threading.Tasks.TaskCompletionSource<bool>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
			lock (_themeApplyTcsLock)
			{
				_themeApplyTcs = tcs;
			}

			try
			{
				WallpaperSettingsCommitted?.Invoke(this, EventArgs.Empty);
			}
			catch (Exception invokeEx)
			{
				if (gen == _themeApplyGeneration)
				{
					ShowStatusBar("Failed to apply theme", 3000);
					IsThemeCommitting = false;
					OnPropertyChanged(nameof(IsThemeCommitting));
				}
				tcs?.TrySetResult(false);
				System.Diagnostics.Debug.WriteLine($"[ThemeEditor] WallpaperSettingsCommitted failed: {invokeEx.Message}");
				return;
			}

			bool success = false;
			try
			{
				success = await tcs.Task;
			}
			catch
			{
				success = false;
			}

			// Stale generation: a newer apply superseded this one — do nothing.
			if (gen != _themeApplyGeneration) return;

			if (success)
			{
				ShowStatusBar("Theme applied successfully", 2500);
				IsThemeCommitting = false;
				OnPropertyChanged(nameof(IsThemeCommitting));
				ExitThemeEditorToTheme();
			}
			else
			{
				ShowStatusBar("Failed to apply theme", 3000);
				IsThemeCommitting = false;
				OnPropertyChanged(nameof(IsThemeCommitting));
				// Keep Theme Editor open on failure.
			}
		}
		catch (Exception ex)
		{
			if (gen != 0 && gen == _themeApplyGeneration)
			{
				ShowStatusBar("Failed to apply theme", 3000);
				IsThemeCommitting = false;
				OnPropertyChanged(nameof(IsThemeCommitting));
			}
			System.Diagnostics.Debug.WriteLine($"[ThemeEditor] SaveThemeEdit failed: {ex.Message}");
		}
		finally
		{
			if (tcs != null)
			{
				lock (_themeApplyTcsLock)
				{
					if (_themeApplyTcs == tcs)
						_themeApplyTcs = null;
				}
			}
		}
	}
	private void CancelThemeEdit()
	{
		try { _previewCts?.Cancel(); } catch { }
		ExitThemeEditorToTheme();
	}

	/// <summary>
	/// Exits the Theme Editor and returns to the Themes page without pushing theme_edit
	/// onto the navigation history. Clears any stale theme_edit entries from the stack
	/// so the Back button does not loop back into the editor.
	/// </summary>
	private void ExitThemeEditorToTheme()
	{
		// Remove all consecutive theme_edit entries left by OpenThemeEditor push
		var temp = new System.Collections.Generic.List<string>();
		while (_viewHistory.Count > 0)
		{
			var top = _viewHistory.Pop();
			if (!string.Equals(top, "theme_edit", StringComparison.OrdinalIgnoreCase))
			{
				temp.Add(top);
				break;
			}
			// discard theme_edit from history
		}
		for (int i = temp.Count - 1; i >= 0; i--)
		{
			_viewHistory.Push(temp[i]);
		}
		CurrentView = "theme";
		ShowSettings = false;
		LoadWallpapers();
		OnPropertyChanged("CanNavigateBack");
	}
	private bool _isLoadingWallpapers;
	private System.Threading.CancellationTokenSource? _wallpaperPreloadCts;
	private readonly object _wallpaperPreloadGate = new();
	private readonly List<Task> _wallpaperPreloadTasks = new();

	private void StartWallpaperPreload(IEnumerable<string> sources)
	{
		// PERFTEST GATE: Skip wallpaper preload if MUSICPLAYER_PERFTEST_NOWALLPAPERWARMUP=1 or NOWARMUP=1
		if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_NOWALLPAPERWARMUP") == "1" ||
		    Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_NOWARMUP") == "1")
		{
			LogHelper.LogInfo("[Wallpaper] StartWallpaperPreload SKIPPED (PERFTEST gate)");
			return;
		}

		if (_backgroundTaskRegistry.IsStopping)
		{
			return;
		}

		var cts = new CancellationTokenSource();
		var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		Task task = RunWallpaperPreloadAsync(sources.ToArray(), cts, start.Task);
		CancellationTokenSource? previous;
		lock (_wallpaperPreloadGate)
		{
			previous = _wallpaperPreloadCts;
			_wallpaperPreloadCts = cts;
			_wallpaperPreloadTasks.RemoveAll(existing => existing.IsCompleted);
			_wallpaperPreloadTasks.Add(task);
		}

		TryCancel(previous);
		start.TrySetResult();
	}

	private async Task RunWallpaperPreloadAsync(
		string[] sources,
		CancellationTokenSource cts,
		Task start)
	{
		try
		{
			await start.ConfigureAwait(false);
			int targetDecodeWidth = MusicPlayer.Utilities.WallpaperDecodeCache.GetDisplayDecodeWidth();
			await MusicPlayer.Utilities.WallpaperDecodeCache.PreloadAsync(sources, targetDecodeWidth, cts.Token)
				.ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cts.IsCancellationRequested)
		{
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Wallpaper preload failed");
		}
		finally
		{
			lock (_wallpaperPreloadGate)
			{
				if (ReferenceEquals(_wallpaperPreloadCts, cts))
				{
					_wallpaperPreloadCts = null;
				}
			}
			cts.Dispose();
		}
	}

	private void CancelWallpaperPreload()
	{
		CancellationTokenSource? cts;
		lock (_wallpaperPreloadGate)
		{
			cts = _wallpaperPreloadCts;
			_wallpaperPreloadCts = null;
		}
		TryCancel(cts);
	}

	private async Task<bool> StopWallpaperPreloadsAsync(TimeSpan timeout)
	{
		CancelWallpaperPreload();
		Task[] tasks;
		lock (_wallpaperPreloadGate)
		{
			tasks = _wallpaperPreloadTasks.ToArray();
		}

		if (tasks.Length == 0) return true;
		Task all = Task.WhenAll(tasks);
		if (await Task.WhenAny(all, Task.Delay(timeout)).ConfigureAwait(false) != all)
		{
			_logger.LogError(
				"Wallpaper preload tasks did not stop within {Timeout}",
				timeout);
			return false;
		}

		try
		{
			await all.ConfigureAwait(false);
			lock (_wallpaperPreloadGate)
			{
				_wallpaperPreloadTasks.RemoveAll(existing => existing.IsCompleted);
			}
			return true;
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Wallpaper preload shutdown failed");
			return false;
		}
	}

	/// <returns>true when wallpapers are loaded (or someone else is loading them);
	/// false when aborted because the user interacted — the caller should retry later.</returns>
	private async Task<bool> EnsureWallpapersLoadedAsync(bool forceReload = false, bool abortIfUserActive = false, CancellationToken cancellationToken = default)
	{
		// PERFTEST GATE: Skip wallpaper loading if MUSICPLAYER_PERFTEST_NOWALLPAPERWARMUP=1 or NOWARMUP=1
		if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_NOWALLPAPERWARMUP") == "1" ||
		    Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_NOWARMUP") == "1")
		{
			LogHelper.LogInfo("[Wallpaper] EnsureWallpapersLoadedAsync SKIPPED (PERFTEST gate)");
			return false;
		}

		if (cancellationToken.IsCancellationRequested) return false;
		if (!forceReload && Wallpapers.Count > 0)
		{
			FilterWallpapers();
			return true;
		}

		if (_isLoadingWallpapers) return true;
		_isLoadingWallpapers = true;

		try
		{
				string saved = _db.GetSetting("app_wallpaper", "");
				// Resolve: catalog entry, personal file path, or default.
				var resolvedEntry = WallpaperCatalog.Resolve(saved);
				string resolvedUri = resolvedEntry != null ? resolvedEntry.ResourceUri : string.Empty;
				bool isPersonalFile = false;
				if (string.IsNullOrEmpty(resolvedUri) && !string.IsNullOrEmpty(saved))
				{
					// Check if it's a valid personal file path.
					if (System.IO.File.Exists(saved))
					{
						resolvedUri = saved;
						isPersonalFile = true;
					}
					else
					{
						// Unresolvable: fall back to default.
						resolvedEntry = WallpaperCatalog.FindById(WallpaperCatalog.DefaultId);
						resolvedUri = resolvedEntry != null ? resolvedEntry.ResourceUri : string.Empty;
					}
				}

				var result = await Task.Run(() =>
				{
					var cats = new List<string>();
					var items = new List<WallpaperItem>();
					if (cancellationToken.IsCancellationRequested) return (cats, items, aborted: true);

					foreach (var cat in WallpaperCatalog.All.Select(e => e.Category).Distinct())
					{
						cats.Add(cat);
					}

					foreach (var entry in WallpaperCatalog.All)
					{
						if (cancellationToken.IsCancellationRequested) return (cats, items, aborted: true);

						var thumbSource = Converters.WallpaperThumbnailConverter.GetThumbnail(entry.ThumbnailUri, 240);

						items.Add(new WallpaperItem
						{
							FilePath = entry.ResourceUri,
							ThumbnailPath = entry.ThumbnailUri,
							ThumbnailSource = thumbSource,
							FileName = System.IO.Path.GetFileNameWithoutExtension(entry.FileName),
							Category = entry.Category,
							StableId = entry.Id,
							ResourceUri = entry.ResourceUri,
							IsSelected = !string.IsNullOrEmpty(saved) && (
								string.Equals(entry.ResourceUri, saved, StringComparison.OrdinalIgnoreCase) ||
								string.Equals(entry.Id, saved, StringComparison.OrdinalIgnoreCase) ||
								(resolvedEntry != null && entry.Id == resolvedEntry.Id))
						});
					}

					LogHelper.LogInfo("[Wallpaper] catalog loaded " + items.Count + " images in " + cats.Count + " categories");
					return (cats, items, aborted: false);
				});

			if (result.aborted) return false;
			if (cancellationToken.IsCancellationRequested) return false;

			await DispatchAsync(() =>
			{
				WallpaperCategories.Clear();
				WallpaperCategories.Add("All");
				WallpaperCategories.AddRange(result.cats.Distinct());
				Wallpapers.ReplaceAll(result.items);
				if (!string.IsNullOrEmpty(resolvedUri))
				{
					BackgroundImagePath = resolvedUri;
					if (!isPersonalFile && resolvedEntry != null && !string.Equals(saved, resolvedEntry.Id, StringComparison.Ordinal))
					{
						_db.SetSetting("app_wallpaper", resolvedEntry.Id);
					}
				}
				FilterWallpapers();
			});
			var allUris = result.items.Select(i => !string.IsNullOrEmpty(i.ResourceUri) ? i.ResourceUri : i.FilePath)
				.Where(s => !string.IsNullOrWhiteSpace(s))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();

			// Prioritize currently selected wallpaper if present.
			if (!string.IsNullOrEmpty(resolvedUri) && allUris.Contains(resolvedUri))
			{
				allUris.Remove(resolvedUri);
				allUris.Insert(0, resolvedUri);
			}

			StartWallpaperPreload(allUris);
			return true;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			return false;
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "EnsureWallpapersLoadedAsync failed");
			// Fallback to default
			var defaultEntry = WallpaperCatalog.FindById(WallpaperCatalog.DefaultId);
			if (defaultEntry != null)
			{
				BackgroundImagePath = defaultEntry.ResourceUri;
			}
			return true;
		}
		finally
		{
			_isLoadingWallpapers = false;
		}
	}

	private void LoadWallpapers()
	{
		if (Wallpapers.Count > 0)
		{
			FilterWallpapers();
			return;
		}
		StartTrackedBackgroundTask("EnsureWallpapersLoaded", ct => EnsureWallpapersLoadedAsync(false, false, ct));
	}
	private void FilterWallpapers()
	{
		string cat = _selectedWallpaperCategory;
		var list = new List<WallpaperItem>();
		foreach (var wp in Wallpapers)
		{
			if (cat == "All" || string.Equals(wp.Category, cat, StringComparison.OrdinalIgnoreCase))
				list.Add(wp);
		}
		FilteredWallpapers.ReplaceAll(list);
	}
	private readonly object _settingsSaveLock = new();
	private Task _settingsSaveChain = Task.CompletedTask;
	private long _settingsSaveSeq;

	private void SelectWallpaper(WallpaperItem? item)
	{
		if (item == null) return;

		string targetId = !string.IsNullOrEmpty(item.StableId) ? item.StableId : (!string.IsNullOrEmpty(item.ResourceUri) ? item.ResourceUri : item.FilePath);

		var currentSelected = Wallpapers.FirstOrDefault(w => w.IsSelected);
		string currentId = currentSelected != null
			? (!string.IsNullOrEmpty(currentSelected.StableId) ? currentSelected.StableId : (!string.IsNullOrEmpty(currentSelected.ResourceUri) ? currentSelected.ResourceUri : currentSelected.FilePath))
			: string.Empty;

		bool isSame = !string.IsNullOrEmpty(targetId) && string.Equals(targetId, currentId, StringComparison.OrdinalIgnoreCase);

		if (isSame)
		{
			if (item.IsLoading)
			{
				// Selected wallpaper is still loading -> do not start second loading, do not reset progress.
				return;
			}
			else
			{
				// Selected wallpaper and already applied -> No-op.
				return;
			}
		}

		foreach (var wp in Wallpapers)
		{
			bool should = ReferenceEquals(wp, item);
			if (wp.IsSelected != should) wp.IsSelected = should;
			if (!should)
			{
				wp.IsLoading = false;
				wp.HasLoadError = false;
				wp.LoadProgress = 0;
			}
		}
		item.IsLoading = true;
		item.LoadProgress = 0;
		item.HasLoadError = false;
		BackgroundImagePath = !string.IsNullOrEmpty(item.ResourceUri) ? item.ResourceUri : item.FilePath;
		SaveWallpaperSettingOrdered(!string.IsNullOrEmpty(item.StableId) ? item.StableId : item.FilePath);
	}

	// Ordered, non-blocking settings persistence: chained FIFO on pool threads so
	// rapid selections can never persist out of order (stale-after-newer), with a
	// sequence guard as backstop. Same read-modify-write as before, just off-UI.
	private void SaveWallpaperSettingOrdered(string filePath)
	{
		long seq = System.Threading.Interlocked.Increment(ref _settingsSaveSeq);
		Task prev;
		lock (_settingsSaveLock) { prev = _settingsSaveChain; _settingsSaveChain = prev.ContinueWith(_ => SaveWallpaperSettingNow(filePath, seq), TaskScheduler.Default); }
	}

	private void SaveWallpaperSettingNow(string filePath, long seq)
	{
		try
		{
			if (seq != System.Threading.Volatile.Read(ref _settingsSaveSeq)) return;
			_db.SetSetting("app_wallpaper", filePath);
		}
		catch { }
	}
	private void SelectWallpaperCategory(string? category)
	{
		if (!string.IsNullOrEmpty(category))
			SelectedWallpaperCategory = category;
	}
	private void OpenGenreTracks(string? genre)
	{
		if (genre == null)
		{
			return;
		}
		List<MusicTrack> genreTracks = _db.GetGenreTracks(genre);
		Tracks.Clear();
		foreach (MusicTrack item in genreTracks)
		{
			Tracks.Add(item);
		}
		CurrentView = "songs";
	}
	private void OpenFolderTracks(string? filePath)
	{
		if (filePath == null)
		{
			return;
		}
		string directoryName = Path.GetDirectoryName(filePath);
		if (directoryName == null)
		{
			return;
		}
		List<MusicTrack> folderTracks = _db.GetFolderTracks(directoryName);
		Tracks.Clear();
		foreach (MusicTrack item in folderTracks)
		{
			Tracks.Add(item);
		}
		CurrentView = "songs";
	}
	private void SetOutputDevice(object? deviceParam)
	{
		if (deviceParam is int num)
		{
			_playback.Engine.DeviceNumber = num;
			_settings.OutputDevice = num;
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnCurrentViewChanged(string? oldView, string value)
	{
		if (string.Equals(value, "folders", StringComparison.OrdinalIgnoreCase))
		{
			// Back at the root: drop the deep trail synchronously so it can
			// never flash when a folder is re-entered.
			FolderBreadcrumbs.Clear();
			FolderDetailUnifiedRows.ReplaceAll(new List<object>());
		}
		if (!string.Equals(value, "theme", StringComparison.OrdinalIgnoreCase))
		{
			CancelWallpaperPreload();
		}
		bool preserveSearch = value is "songs" or "artists" or "albums" or "genres" or "folders" or "artist_detail" or "album_detail";
		long t0 = Stopwatch.GetTimestamp();
		double freq = Stopwatch.Frequency;
		ApplyPendingLibrarySortForScope(CurrentSortScope());
		long t1 = Stopwatch.GetTimestamp();
		if (!preserveSearch)
		{
			IsSearching = false;
			if (!string.IsNullOrEmpty(SearchQuery))
			{
				SearchQuery = string.Empty;
				SearchResults.Clear();
				FilteredArtists.Clear();
				FilteredAlbums.Clear();
				FilteredGenres.Clear();
				OnPropertyChanged("HasNoSearchResults");
			}
		}
		OnPropertyChanged("IsTrackListView");
		OnPropertyChanged("IsSearchableView");
		OnPropertyChanged("IsNonTrackListSearchableView");
		OnPropertyChanged("CurrentTrackListTitle");
		OnPropertyChanged("CurrentPageTitle");
		long t2 = Stopwatch.GetTimestamp();
		if (oldView == "songs" || value == "songs")
		{
			OnPropertyChanged("DisplayedTracks");
		}
		NotifyDedicatedDisplayedTracks(oldView);
		NotifyDedicatedDisplayedTracks(value);
		long t3 = Stopwatch.GetTimestamp();
		OnPropertyChanged("CanNavigateBack");
		OnPropertyChanged("HasNoMusic");
		OnPropertyChanged("IsCurrentTabLoading");
		long t4 = Stopwatch.GetTimestamp();
		if (MusicPlayer.Diagnostics.NavigationProbe.Enabled)
		{
			LogHelper.LogInfo($"[NAV-DETAIL-OVC] view='{value}' sortMs={(t1 - t0) * 1000.0 / freq:0.00} dispTracksMs={(t3 - t2) * 1000.0 / freq:0.00} hasNoMusicMs={(t4 - t3) * 1000.0 / freq:0.00}");
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnSearchQueryChanged(string value)
	{
		IDisposable? operation = _uiOps.TryBegin("Search");
		if (operation == null) return;
		string value2 = value;

		CancellationTokenSource? previous = _searchCts;
		try { previous?.Cancel(); } catch (ObjectDisposedException) { }
		try { previous?.Dispose(); } catch (ObjectDisposedException) { }

		CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_uiOps.Token);
		_searchCts = linked;
		CancellationToken token = linked.Token;
		ObservableCollection<MusicTrack> source = GetCurrentViewSource();
		Task.Run(async delegate
		{
			try
			{
				await Task.Delay(200, token);
				if (token.IsCancellationRequested) return;

				List<MusicTrack> results;
				if (string.IsNullOrWhiteSpace(value2))
				{
					results = new List<MusicTrack>();
				}
				else
				{
					string q = value2.Trim();
					results = source.Where((MusicTrack t) => (!string.IsNullOrEmpty(t.Title) && t.Title.Contains(q, StringComparison.OrdinalIgnoreCase)) || (!string.IsNullOrEmpty(t.Artist) && t.Artist.Contains(q, StringComparison.OrdinalIgnoreCase)) || (!string.IsNullOrEmpty(t.Album) && t.Album.Contains(q, StringComparison.OrdinalIgnoreCase)) || (!string.IsNullOrEmpty(t.Genre) && t.Genre.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
				}
				string qTrim = value2?.Trim() ?? "";
				bool flag = !string.IsNullOrWhiteSpace(qTrim);
				List<MusicTrack> filteredArtists = (flag ? Artists.Where((MusicTrack t) => !string.IsNullOrEmpty(t.Artist) && t.Artist.Contains(qTrim, StringComparison.OrdinalIgnoreCase)).ToList() : new List<MusicTrack>());
				List<MusicTrack> filteredAlbums = (flag ? Albums.Where((MusicTrack t) => !string.IsNullOrEmpty(t.Album) && t.Album.Contains(qTrim, StringComparison.OrdinalIgnoreCase)).ToList() : new List<MusicTrack>());
				List<MusicTrack> filteredGenres = (flag ? Genres.Where((MusicTrack t) => !string.IsNullOrEmpty(t.Genre) && t.Genre.Contains(qTrim, StringComparison.OrdinalIgnoreCase)).ToList() : new List<MusicTrack>());
				await DispatchAsync(delegate
				{
					SearchResults.ReplaceAll(results);
					// Only the list of the visible tab is published; the other two
					// are published when their tab is opened. Every published list
					// is a Reset of a collection that can hold thousands of items.
					_pendingFilteredArtists = filteredArtists;
					_pendingFilteredAlbums = filteredAlbums;
					_pendingFilteredGenres = filteredGenres;
					PublishFilteredForCurrentTab();
					OnPropertyChanged("DisplayedTracks");
					NotifyAllDedicatedDisplayedTracks();
					OnPropertyChanged("DisplayedArtists");
					OnPropertyChanged("DisplayedAlbums");
					OnPropertyChanged("DisplayedGenres");
					OnPropertyChanged("HasNoSearchResults");
					OnPropertyChanged("HasNoMusic");
					OnPropertyChanged("IsSearchActive");
				});
			}
			catch (TaskCanceledException)
			{
			}
			catch (Exception exception)
			{
				_logger.LogError(exception, "Search failed for '{Query}'", value2);
			}
			finally
			{
				operation?.Dispose();
			}
		});
	}

	private List<MusicTrack>? _pendingFilteredArtists;
	private List<MusicTrack>? _pendingFilteredAlbums;
	private List<MusicTrack>? _pendingFilteredGenres;

	/// <summary>
	/// Publishes the filtered list of the tab that is on screen. The other two
	/// stay pending until their tab is opened, so a search no longer resets
	/// three collections that nobody is looking at.
	/// </summary>
	private void PublishFilteredForCurrentTab()
	{
		switch (CurrentTab)
		{
			case "artists":
				if (_pendingFilteredArtists != null)
				{
					FilteredArtists.ReplaceAll(_pendingFilteredArtists);
					_pendingFilteredArtists = null;
					OnPropertyChanged("DisplayedArtists");
					OnPropertyChanged("HasNoSearchResults");
				}
				break;
			case "albums":
				if (_pendingFilteredAlbums != null)
				{
					FilteredAlbums.ReplaceAll(_pendingFilteredAlbums);
					_pendingFilteredAlbums = null;
					OnPropertyChanged("DisplayedAlbums");
					OnPropertyChanged("HasNoSearchResults");
				}
				break;
			case "genres":
				if (_pendingFilteredGenres != null)
				{
					FilteredGenres.ReplaceAll(_pendingFilteredGenres);
					_pendingFilteredGenres = null;
					OnPropertyChanged("DisplayedGenres");
					OnPropertyChanged("HasNoSearchResults");
				}
				break;
		}
	}

	/// <summary>
	/// Re-applies the active search to a collection that has just been loaded.
	///
	/// Searching before a tab was opened produced an empty filtered list
	/// (the collection was still empty at that moment) and the tab stayed empty
	/// after its data arrived.
	/// </summary>
	private void RefilterLoadedCollection(ObservableCollection<MusicTrack> collection, string scope)
	{
		if (!IsSearchActive) return;
		string query = SearchQuery?.Trim() ?? string.Empty;
		if (string.IsNullOrWhiteSpace(query)) return;

		List<MusicTrack> filtered = scope switch
		{
			"artists" => collection.Where(t => !string.IsNullOrEmpty(t.Artist) && t.Artist.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList(),
			"albums" => collection.Where(t => !string.IsNullOrEmpty(t.Album) && t.Album.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList(),
			"genres" => collection.Where(t => !string.IsNullOrEmpty(t.Genre) && t.Genre.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList(),
			_ => new List<MusicTrack>()
		};

		switch (scope)
		{
			case "artists":
				FilteredArtists.ReplaceAll(filtered);
				_pendingFilteredArtists = null;
				OnPropertyChanged("DisplayedArtists");
				break;
			case "albums":
				FilteredAlbums.ReplaceAll(filtered);
				_pendingFilteredAlbums = null;
				OnPropertyChanged("DisplayedAlbums");
				break;
			case "genres":
				FilteredGenres.ReplaceAll(filtered);
				_pendingFilteredGenres = null;
				OnPropertyChanged("DisplayedGenres");
				break;
		}

		OnPropertyChanged("HasNoSearchResults");
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnIsSearchingChanged(bool value)
	{
		OnPropertyChanged("DisplayedTracks");
		OnPropertyChanged("DisplayedArtists");
		OnPropertyChanged("DisplayedAlbums");
		OnPropertyChanged("DisplayedGenres");
		OnPropertyChanged("HasNoSearchResults");
		OnPropertyChanged("HasNoMusic");
		OnPropertyChanged("IsSearchActive");
		if (!value && !string.IsNullOrEmpty(SearchQuery))
		{
			SearchQuery = string.Empty;
			SearchResults.Clear();
			FilteredArtists.Clear();
			FilteredAlbums.Clear();
			FilteredGenres.Clear();
			_pendingFilteredArtists = null;
			_pendingFilteredAlbums = null;
			_pendingFilteredGenres = null;
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnCurrentTrackChanged(MusicTrack? value)
	{
		OnPropertyChanged("CurrentPlayingTrackId");
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnVolumeChanged(float value)
	{
		float v = value > 1f ? value / 100f : value;
		_playback.Engine.Volume = v;
		_settings.Volume = v;
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBalanceChanged(float value)
	{
		_playback.Engine.Balance = value;
		_settings.Balance = value;
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnSpeedChanged(float value)
	{
		_playback.Engine.Speed = value;
		_settings.Speed = value;
		OnPropertyChanged("CurrentSpeedDisplay");
		OnPropertyChanged("SpeedLog");
		_isSyncingSpeedText = true;
		OnPropertyChanged("SpeedText");
		_isSyncingSpeedText = false;
		OnPropertyChanged("SpeedButtonLabel");
		OnPropertyChanged("IsSpeedPitchModified");
		if (_linkSpeedPitch) ApplyLinkFromSpeed();
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnPitchChanged(float value)
	{
		_playback.Engine.Pitch = value;
		_settings.Pitch = value;
		OnPropertyChanged("CurrentPitchDisplay");
		OnPropertyChanged("PitchDisplay");
		OnPropertyChanged("PitchLog");
		_isSyncingPitchText = true;
		OnPropertyChanged("PitchText");
		_isSyncingPitchText = false;
		OnPropertyChanged("SpeedButtonLabel");
		OnPropertyChanged("IsSpeedPitchModified");
		if (_linkSpeedPitch) ApplyLinkFromPitch();
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnCurrentlyPlayingPageChanged(CurrentlyPlayingPage value)
	{
		OnPropertyChanged("IsAlbumArtPage");
		OnPropertyChanged("IsLyricsPage");
		OnPropertyChanged("IsVisualizerPage");
	}

	private bool _isApplyingEqPreset;
	private string? _lastAppliedEqPresetName;
	private readonly object _eqSaveLock = new();
	private readonly float[] _pendingBandSaves = new float[10];
	private readonly bool[] _bandSavePending = new bool[10];
	private Timer? _eqSaveTimer;

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnCurrentEqPresetChanged(EqPreset value)
	{
		if (value == null || _isApplyingEqPreset) return;
		if (string.Equals(value.Name, _lastAppliedEqPresetName, StringComparison.Ordinal)) return;
		_lastAppliedEqPresetName = value.Name;

		_isApplyingEqPreset = true;
		try
		{
			if (value.Name == "Custom")
			{
				float[] gains = new float[10];
				for (int i = 0; i < 10; i++)
				{
					var s = _db.GetSetting($"pref_eq_band_{i}", "0");
					float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out gains[i]);
					gains[i] = Math.Clamp(gains[i], -15f, 15f);
				}
				ApplyBandsInternal(gains);
			}
			else
			{
				ApplyBandsInternal(value.BandGains);
			}
			_db.SetSetting("pref_eq_preset", value.Name);
			ShowStatusBar("Preset applied", 2400);
		}
		finally
		{
			_isApplyingEqPreset = false;
		}
	}

	private void ApplyBandsInternal(float[] gains)
	{
		if (gains == null || gains.Length < 10) return;
		Band0 = gains[0];
		Band1 = gains[1];
		Band2 = gains[2];
		Band3 = gains[3];
		Band4 = gains[4];
		Band5 = gains[5];
		Band6 = gains[6];
		Band7 = gains[7];
		Band8 = gains[8];
		Band9 = gains[9];
		_playback.Engine.SetAllBands(gains);
	}

	private void HandleBandChange(int band, float value)
	{
		_playback.Engine.SetBandGain(band, value);
		if (_isApplyingEqPreset) return;

		lock (_eqSaveLock)
		{
			_pendingBandSaves[band] = value;
			_bandSavePending[band] = true;
			_eqSaveTimer?.Dispose();
			_eqSaveTimer = new Timer(_ => FlushPendingBandSaves(), null, 250, Timeout.Infinite);
		}

		if (CurrentEqPreset?.Name != "Custom")
		{
			var custom = EqPresets.FirstOrDefault(p => p.Name == "Custom");
			if (custom != null)
			{
				_currentEqPreset = custom;
				OnPropertyChanged(nameof(CurrentEqPreset));
				_db.SetSetting("pref_eq_preset", "Custom");
			}
		}
	}

	private void FlushPendingBandSaves()
	{
		lock (_eqSaveLock)
		{
			for (int i = 0; i < 10; i++)
			{
				if (_bandSavePending[i])
				{
					_db.SetSetting($"pref_eq_band_{i}", _pendingBandSaves[i].ToString(System.Globalization.CultureInfo.InvariantCulture));
					_bandSavePending[i] = false;
				}
			}
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnEqEnabledChanged(bool value)
	{
		_playback.Engine.EqualizerEnabled = value;
		_settings.EqualizerEnabled = value;
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBand0Changed(float value) => HandleBandChange(0, value);

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBand1Changed(float value) => HandleBandChange(1, value);

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBand2Changed(float value) => HandleBandChange(2, value);

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBand3Changed(float value) => HandleBandChange(3, value);

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBand4Changed(float value) => HandleBandChange(4, value);

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBand5Changed(float value) => HandleBandChange(5, value);

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBand6Changed(float value) => HandleBandChange(6, value);

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBand7Changed(float value) => HandleBandChange(7, value);

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBand8Changed(float value) => HandleBandChange(8, value);

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBand9Changed(float value) => HandleBandChange(9, value);

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBassBoostStrengthChanged(float value)
	{
		_playback.Engine.BassBoostStrength = value;
		_settings.BassBoostStrength = value;
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnBassBoostEnabledChanged(bool value)
	{
		_playback.Engine.BassBoostEnabled = value;
		_settings.BassBoostEnabled = value;
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnVirtualizerStrengthChanged(float value)
	{
		_playback.Engine.VirtualizerStrength = value;
		_settings.VirtualizerStrength = value;
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnVirtualizerEnabledChanged(bool value)
	{
		_playback.Engine.VirtualizerEnabled = value;
		_settings.VirtualizerEnabled = value;
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnReverbPresetChanged(ReverbPreset value)
	{
		_playback.Engine.ReverbPreset = value;
		_db.SetSetting("pref_reverb_preset", ((int)value).ToString());
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnReverbEnabledChanged(bool value)
	{
		_playback.Engine.ReverbEnabled = value;
		_db.SetSetting("pref_reverb_enabled", value.ToString());
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnLoudnessEnabledChanged(bool value)
	{
		_playback.Engine.LoudnessEnabled = value;
		_db.SetSetting("pref_loudness_enabled", value.ToString());
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnLoudnessGainChanged(float value)
	{
		_playback.Engine.LoudnessGain = value;
		_db.SetSetting("pref_loudness_gain", value.ToString());
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnPreampDbChanged(float value)
	{
		_playback.Engine.PreampDb = value;
		_db.SetSetting("pref_eq_preamp", value.ToString(System.Globalization.CultureInfo.InvariantCulture));
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnCurrentSoundEffectChanged(int value)
	{
		_playback.Engine.ActiveSoundEffect = (SoundEffectType)value;
		_settings.SoundEffect = value;
		if (value == 4)
		{
			if (!IsMagicSoundOn)
			{
				_isMagicSoundOn = true;
				OnPropertyChanged("IsMagicSoundOn");
			}
		}
		else if (IsMagicSoundOn)
		{
			_isMagicSoundOn = false;
			OnPropertyChanged("IsMagicSoundOn");
		}
	}

	public void ResetEqualizer()
	{
		_isApplyingEqPreset = true;
		try
		{
			float[] flat = new float[10];
			ApplyBandsInternal(flat);
			_playback.Engine.ResetEqualizer();

			for (int i = 0; i < 10; i++)
			{
				_db.SetSetting($"pref_eq_band_{i}", "0");
			}

			var normal = EqPresets.FirstOrDefault(p => p.Name == "Normal") ?? EqPresets.FirstOrDefault(p => p.Name == "Flat");
			if (normal != null)
			{
				_currentEqPreset = normal;
				OnPropertyChanged(nameof(CurrentEqPreset));
				_db.SetSetting("pref_eq_preset", normal.Name);
			}
		}
		finally
		{
			_isApplyingEqPreset = false;
		}
	}

	[GeneratedCode("CommunityToolkit.Mvvm.SourceGenerators.ObservablePropertyGenerator", "8.4.0.0")]
	private void OnIsMagicSoundOnChanged(bool value)
	{
		if (value)
		{
			if (CurrentSoundEffect != 4)
			{
				CurrentSoundEffect = 4;
			}
		}
		else if (CurrentSoundEffect == 4)
		{
			CurrentSoundEffect = -1;
		}
	}

}
