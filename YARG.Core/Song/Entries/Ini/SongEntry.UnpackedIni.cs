using System;
using System.Collections.Generic;
using System.IO;
using YARG.Core.Chart.Loaders.UltraStar;
using YARG.Core.Song.Cache;
using YARG.Core.IO;
using YARG.Core.IO.Ini;
using YARG.Core.Audio;
using YARG.Core.Venue;
using System.Linq;
using YARG.Core.Logging;
using YARG.Core.Extensions;

namespace YARG.Core.Song
{
    internal sealed class UnpackedIniEntry : IniSubEntry
    {
        private readonly DateTime? _iniLastWrite;
        private readonly string? _shortname;
        public string? Shortname => _shortname;
        private readonly string? _updateMidiPath;
        internal override string? UpdateMidiPath => _updateMidiPath;
        private readonly string? _updateMoggPath;
        private readonly string? _updateImagePath;
        private RBAudio<int> _indices = RBAudio<int>.Empty;
        private RBAudio<float> _panning = RBAudio<float>.Empty;
        private readonly AbridgedFileInfo? _dtaFile; // Fallback metadata dta used when there's no song.ini. FullName is relative to the song folder
        // US only: the folder's mtime at scan time. Adding, removing or renaming a sibling
        // chart changes it, which forces a rescan (and re-pairing) instead of trusting a
        // cached entry that was scanned before that sibling existed.
        private readonly DateTime _directoryLastWrite;

        public override EntryType SubType => EntryType.Ini;

        internal override void Serialize(MemoryStream stream, CacheWriteIndices node)
        {
            stream.WriteByte((byte) _chartFormat);
            // Here, not with IniSubEntry's fields: cache reload checks the chart file exists
            // before it reads those.
            stream.Write(_chartFileName);
            stream.Write(_chartLastWrite.ToBinary(), Endianness.Little);
            stream.Write(_iniLastWrite.HasValue);
            if (_iniLastWrite.HasValue)
            {
                stream.Write(_iniLastWrite.Value.ToBinary(), Endianness.Little);
            }

            stream.Write(_shortname != null);
            if (_shortname != null)
            {
                stream.Write(_shortname);
            }

            stream.Write(_updateMidiPath != null);
            if (_updateMidiPath != null)
            {
                stream.Write(_updateMidiPath);
            }

            stream.Write(_updateMoggPath != null);
            if (_updateMoggPath != null)
            {
                stream.Write(_updateMoggPath);
            }

            stream.Write(_updateImagePath != null);
            if (_updateImagePath != null)
            {
                stream.Write(_updateImagePath);
            }

            IniAudioSerializer.WriteAudio(in _indices, stream);
            IniAudioSerializer.WriteAudio(in _panning, stream);

            stream.Write(_dtaFile.HasValue);
            if (_dtaFile.HasValue)
            {
                _dtaFile.Value.Serialize(stream);
            }

            if (_chartFormat == ChartFormat.UltraStar)
            {
                // Empty name means this entry wasn't merged with a duet file.
                stream.Write(_harmonyChartFileName);
                if (_harmonyChartFileName.Length > 0)
                {
                    stream.Write(_harmonyChartLastWrite.ToBinary(), Endianness.Little);
                }
                stream.Write(_directoryLastWrite.ToBinary(), Endianness.Little);
            }
            base.Serialize(stream, node);
        }

        public override StemMixer? LoadAudio(float speed, double volume, bool enableCensoring, params SongStem[] ignoreStems)
        {
            if (_updateMoggPath != null && File.Exists(_updateMoggPath))
            {
                var updateMoggMixer = LoadUpdateMoggAudio(speed, volume, ignoreStems);
                if (updateMoggMixer != null)
                {
                    return updateMoggMixer;
                }
                YargLogger.LogFormatError("Update mogg at {0} failed to load, falling back to loose audio files", _updateMoggPath);
            }

            var subFiles = GetSubFiles();
            bool clampStemVolume = GlobalAudioHandler.CLAMPED_AUDIO_SOURCES.Contains(_metadata.Source.ToLowerInvariant());

            // Prefer a raw multi-channel .mogg (+ its channel-map sidecar) over split
            // stem files, when both are present.
            if (_chartFormat != ChartFormat.UltraStar)
            {
                var looseMoggMixer = TryLoadMoggAudio(subFiles, speed, volume, clampStemVolume, ignoreStems);
                if (looseMoggMixer != null)
                {
                    return looseMoggMixer;
                }
            }

            var mixer = GlobalAudioHandler.CreateMixer(ToString(), speed, volume, clampStemVolume: clampStemVolume,
                normalize: true);
            if (mixer == null)
            {
                YargLogger.LogError("Failed to create mixer!");
                return null;
            }

            if (_chartFormat == ChartFormat.UltraStar)
            {
                // UltraStar has no stem convention -- the single audio file it references
                // via #AUDIO/#MP3 is loaded directly as the primary (Song) stem.
                if (!string.IsNullOrEmpty(_audioFile) && subFiles.TryGetValue(_audioFile, out var audioPath) &&
                    !ignoreStems.Contains(SongStem.Song))
                {
                    var stream = new FileStream(audioPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
                    if (!mixer.AddChannel(stream, SongStem.Song))
                    {
                        stream.Dispose();
                        YargLogger.LogFormatError("Failed to load stem file {0}", audioPath);
                    }
                }

                if (mixer.Channels.Count == 0)
                {
                    YargLogger.LogError("Failed to add any stems!");
                    mixer.Dispose();
                    return null;
                }
                return mixer;
            }

            var addedCleanStems = new HashSet<SongStem>();
            if (enableCensoring)
            {
                foreach (var stem in IniAudio.SupportedCleanStems)
                {
                    var stemEnum = AudioHelpers.SupportedStems[stem];

                    if (ignoreStems.Contains(stemEnum))
                    {
                        continue;
                    }

                    if (TryLoadStem(stem, stemEnum, subFiles, mixer))
                    {
                        addedCleanStems.Add(stemEnum);
                    }
                }
            }

            foreach (var stem in IniAudio.SupportedStems)
            {
                var stemEnum = AudioHelpers.SupportedStems[stem];

                if (ignoreStems.Contains(stemEnum) || addedCleanStems.Contains(stemEnum))
                {
                    continue;
                }
                TryLoadStem(stem, stemEnum, subFiles, mixer);
            }

            if (!enableCensoring)
            {
                foreach (var stem in IniAudio.SupportedExplicitStems)
                {
                    var stemEnum = AudioHelpers.SupportedStems[stem];

                    if (ignoreStems.Contains(stemEnum))
                    {
                        continue;
                    }
                    TryLoadStem(stem, stemEnum, subFiles, mixer);
                }
            }

            if (mixer.Channels.Count == 0)
            {
                YargLogger.LogFormatError("Failed to add any stems! ({0})", ToString());
                mixer.Dispose();
                return null;
            }

            if (GlobalAudioHandler.LogMixerStatus)
            {
                YargLogger.LogFormatInfo("Loaded {0} stems", mixer.Channels.Count);
            }
            return mixer;
        }

        private StemMixer? LoadUpdateMoggAudio(float speed, double volume, SongStem[] ignoreStems)
        {
            var stream = new FileStream(_updateMoggPath!, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            bool clampStemVolume = GlobalAudioHandler.CLAMPED_AUDIO_SOURCES.Contains(_metadata.Source.ToLowerInvariant());
            return MoggAudioLoader.BuildMixer(stream, ToString(), speed, volume, clampStemVolume,
                in _indices, in _panning, ignoreStems);
        }

        /// <summary>
        /// Looks for a ".mogg" file and a ".dta" channel map in the song folder and, if both are
        /// found, builds a mixer directly from the raw multi-channel mogg instead of split stem
        /// files. The two aren't required to share a name - different rippers/extractors name
        /// their dta after the song, the mogg, or nothing in particular. Returns null (without
        /// logging as an error) if no mogg is present, so the caller can fall back to split stems.
        /// </summary>
        private StemMixer? TryLoadMoggAudio(Dictionary<string, string> subFiles, float speed, double volume,
            bool clampStemVolume, SongStem[] ignoreStems)
        {
            string? moggPath = null;
            foreach (var name in subFiles.Keys)
            {
                if (name.EndsWith(".mogg"))
                {
                    moggPath = subFiles[name];
                    break;
                }
            }
            if (moggPath == null)
            {
                return null;
            }

            string? dtaPath = null;
            foreach (var name in subFiles.Keys)
            {
                if (name.EndsWith(".dta"))
                {
                    dtaPath = subFiles[name];
                    break;
                }
            }
            if (dtaPath == null)
            {
                YargLogger.LogFormatWarning("Found {0} but no .dta channel map alongside it - falling back to split stems", moggPath);
                return null;
            }

            using var dtaBytes = FixedArray.LoadFile(dtaPath);
            if (!MoggAudioLoader.TryParseChannelMap(dtaBytes, out var indices, out var panning))
            {
                return null;
            }

            var stream = new FileStream(moggPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            return MoggAudioLoader.BuildMixer(stream, ToString(), speed, volume, clampStemVolume,
                in indices, in panning, ignoreStems);
        }

        /// <summary>UltraStar only, for now: its one #AUDIO file is the whole mix.</summary>
        protected override bool TryGetExactAudioLength(FileCollection? files, out double seconds)
        {
            seconds = 0;
            return _chartFormat == ChartFormat.UltraStar && files is { } collection
                && collection.FindFile(FileCollection.ToKey(_audioFile), out var audio)
                && AudioLengthReader.TryGetExactLength(audio.FullName, out seconds);
        }

        private static bool TryLoadStem(string stem, SongStem stemEnum, Dictionary<string, string> fileDictionary, StemMixer mixer)
        {
            foreach (var format in IniAudio.SupportedFormats)
            {
                var stemName = stem + format;
                if (fileDictionary.TryGetValue(stemName, out var file))
                {
                    var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
                    if (mixer.AddChannel(stream, stemEnum))
                    {
                        // No duplicates
                        return true;
                    }
                    stream.Dispose();
                    YargLogger.LogFormatError("Failed to load stem file {0}", file);
                }
            }

            return false;
        }

        public override StemMixer? LoadPreviewAudio(float speed, bool enableCensoring)
        {
            foreach (var filename in enableCensoring ? CLEAN_PREVIEW_FILES : PREVIEW_FILES)
            {
                var audioFile = Path.Combine(_location, filename);
                if (File.Exists(audioFile))
                {
                    return GlobalAudioHandler.LoadCustomFile(audioFile, speed, 0, true, SongStem.Preview);
                }
            }
            return LoadAudio(speed, 0, enableCensoring, SongStem.Crowd);
        }

        public override YARGImage? LoadAlbumData()
        {
            var subFiles = GetSubFiles();

            // Prefer a raw DXT texture extracted straight from a CON pack over a
            // re-encoded/converted image, when both are available.
            var dxtImage = TryLoadDXTAlbumArt(subFiles);
            if (dxtImage != null)
            {
                return dxtImage;
            }

            // Same raw DXT format as above, just sourced from songs_updates instead
            // of the song's own folder - covers songs whose art only ships as an update.
            if (_updateImagePath != null && File.Exists(_updateImagePath))
            {
                var updateImage = YARGImage.LoadDXT(_updateImagePath);
                if (updateImage != null)
                {
                    return updateImage;
                }
                YargLogger.LogFormatError("Update image at {0} failed to load", _updateImagePath);
            }

            if (!string.IsNullOrEmpty(_cover) && subFiles.TryGetValue(_cover, out var cover))
            {
                var image = YARGImage.Load(cover);
                if (image != null)
                {
                    return image;
                }
                YargLogger.LogFormatError("Image at {0} failed to load", cover);
            }

            foreach (string albumName in ALBUMART_FILES)
            {
                if (subFiles.TryGetValue(albumName, out var file))
                {
                    var image = YARGImage.Load(file);
                    if (image != null)
                    {
                        return image;
                    }
                    YargLogger.LogFormatError("Image at {0} failed to load", file);
                }
            }
            return null;
        }

        /// <summary>
        /// Looks for a raw ".png_xbox" or ".png_ps3" texture in the song folder.
        /// Both formats are self-describing (dimensions/DXT variant live in the
        /// file's own header), so unlike the mogg case, no sidecar is needed.
        /// </summary>
        private static YARGImage? TryLoadDXTAlbumArt(Dictionary<string, string> subFiles)
        {
            foreach (var name in subFiles.Keys)
            {
                if (name.EndsWith(".png_xbox"))
                {
                    return YARGImage.LoadDXT(subFiles[name]);
                }
                if (name.EndsWith(".png_ps3"))
                {
                    return YARGImage.LoadPS3DXT(subFiles[name]);
                }
            }
            return null;
        }

        public override BackgroundResult? LoadBackground(bool enableCensoring, bool excludeYarground = false)
        {
            var subFiles = GetSubFiles();
            string censorSuffix = enableCensoring ? CLEAN_BACKGROUND_SUFFIX : EXPLICIT_BACKGROUND_SUFFIX;
            if (subFiles.TryGetValue("bg.yarground", out var file) && !excludeYarground)
            {
                var stream = File.OpenRead(file);
                return new BackgroundResult(BackgroundType.Yarground, stream);
            }

            if (subFiles.TryGetValue(_video, out var video))
            {
                var stream = File.OpenRead(video);
                return new BackgroundResult(BackgroundType.Video, stream);
            }

            foreach (var stem in BACKGROUND_FILENAMES)
            {
                foreach (var format in VIDEO_EXTENSIONS)
                {
                    if (subFiles.TryGetValue(stem + censorSuffix + format, out file))
                    {
                        var stream = File.OpenRead(file);
                        return new BackgroundResult(BackgroundType.Video, stream);
                    }
                    if (subFiles.TryGetValue(stem + format, out file))
                    {
                        var stream = File.OpenRead(file);
                        return new BackgroundResult(BackgroundType.Video, stream);
                    }
                }
            }

            if (subFiles.TryGetValue(_background, out file) || TryGetRandomBackgroundImage(subFiles, enableCensoring, out file))
            {
                var image = YARGImage.Load(file!);
                if (image != null)
                {
                    return new BackgroundResult(image);
                }
            }
            return null;
        }

        #nullable disable
        public override FixedArray<byte> LoadMiloData()
        {
            var subFiles = GetSubFiles();
            foreach (var name in subFiles.Keys)
            {
                if (name.EndsWith(".milo_xbox") || name.EndsWith(".milo"))
                {
                    if (subFiles.TryGetValue(name, out var file) && File.Exists(file))
                    {
                        return FixedArray.LoadFile(file);
                    }
                }
            }

            return null;
        }
        // this is included for completeness, but please do not use this
        public override FixedArray<byte> LoadVocData()
        {
            var subFiles = GetSubFiles();
            foreach (var name in subFiles.Keys)
            {
                if (name.EndsWith(".voc"))
                {
                    if (subFiles.TryGetValue(name, out var file) && File.Exists(file))
                    {
                        return FixedArray.LoadFile(file);
                    }
                }
            }

            return null;
        }

        protected override FixedArray<byte> GetChartData(string filename)
        {
            string chartPath = Path.Combine(_location, filename);
            if (!AbridgedFileInfo.Validate(chartPath, in _chartLastWrite))
            {
                return null;
            }

            string iniPath = Path.Combine(_location, "song.ini");
            if (_iniLastWrite.HasValue)
            {
                if (!AbridgedFileInfo.Validate(iniPath, _iniLastWrite.Value) && File.Exists(iniPath))
                {
                    return null;
                }
            }
            else if (File.Exists(iniPath))
            {
                return null;
            }

            return FixedArray.LoadFile(chartPath);
        }

        protected override FixedArray<byte> GetHarmonyChartData()
        {
            if (_harmonyChartFileName.Length == 0)
            {
                return null;
            }

            string harmonyPath = Path.Combine(_location, _harmonyChartFileName);
            if (!AbridgedFileInfo.Validate(harmonyPath, in _harmonyChartLastWrite))
            {
                return null;
            }

            return FixedArray.LoadFile(harmonyPath);
        }
        #nullable restore

        private Dictionary<string, string> GetSubFiles()
        {
            Dictionary<string, string> files = new(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(_location))
            {
                foreach (var file in Directory.EnumerateFiles(_location))
                {
                    // Lowercase keys: LoadMiloData/LoadVocData match extensions against them ordinally.
                    files.Add(FileCollection.ToKey(file[(_location.Length + 1)..]), file);
                }
            }
            return files;
        }

        private UnpackedIniEntry(string directory, in DateTime chartLastWrite, in DateTime? iniLastWrite, in ChartFormat format,
            string? shortname, string? updateMidiPath, string? updateMoggPath, string? updateImagePath,
            AbridgedFileInfo? dtaFile, string chartFileName, in UltraStarCacheTail ultraStar)
            : base(directory, in chartLastWrite, format, chartFileName, ultraStar.HarmonyChartFileName, ultraStar.HarmonyChartLastWrite)
        {
            _iniLastWrite = iniLastWrite;
            _shortname = shortname;
            _updateMidiPath = updateMidiPath;
            _updateMoggPath = updateMoggPath;
            _updateImagePath = updateImagePath;
            _dtaFile = dtaFile;
            _directoryLastWrite = ultraStar.DirectoryLastWrite;
        }

        /// <summary>The UltraStar-only fields <see cref="Serialize"/> writes after the ini's.</summary>
        private readonly struct UltraStarCacheTail
        {
            // Empty when the entry wasn't merged with a duet file.
            public readonly string HarmonyChartFileName;
            public readonly DateTime HarmonyChartLastWrite;
            public readonly DateTime DirectoryLastWrite;

            public UltraStarCacheTail(string harmonyChartFileName, in DateTime harmonyChartLastWrite, in DateTime directoryLastWrite)
            {
                HarmonyChartFileName = harmonyChartFileName;
                HarmonyChartLastWrite = harmonyChartLastWrite;
                DirectoryLastWrite = directoryLastWrite;
            }

            public static readonly UltraStarCacheTail None = new(string.Empty, default, default);

            public static UltraStarCacheTail Read(ref FixedArrayStream stream)
            {
                string harmonyChartFileName = stream.ReadString();
                var harmonyChartLastWrite = harmonyChartFileName.Length > 0 ? DateTime.FromBinary(stream.Read<long>(Endianness.Little)) : default;
                var directoryLastWrite = DateTime.FromBinary(stream.Read<long>(Endianness.Little));
                return new UltraStarCacheTail(harmonyChartFileName, in harmonyChartLastWrite, in directoryLastWrite);
            }

            /// <summary>
            /// Whether the duet file and the folder are unchanged since the scan. The folder's
            /// mtime catches a sibling chart being added, removed or renamed, which could change
            /// how the folder's charts pair up.
            /// </summary>
            public bool IsStillValid(string directory)
            {
                if (HarmonyChartFileName.Length > 0 && !AbridgedFileInfo.Validate(Path.Combine(directory, HarmonyChartFileName), in HarmonyChartLastWrite))
                {
                    return false;
                }
                return Directory.Exists(directory) && AbridgedFileInfo.NormalizedLastWrite(new DirectoryInfo(directory)) == DirectoryLastWrite;
            }
        }

        /// <param name="ultraStarChart"><paramref name="chartInfo"/>, already read and
        /// header-scanned by the caller; otherwise the file is read here.</param>
        /// <param name="duetChart">A duet file sharing this chart's audio (see
        /// CacheHandler.ScanUltraStarCharts). This entry's LeadVocals and metadata still come
        /// from <paramref name="chartInfo"/>, but HarmonyVocals comes from the duet.</param>
        public static ScanExpected<UnpackedIniEntry> ProcessNewEntry(string directory, FileInfo chartInfo, ChartFormat format,
            FileInfo? iniFile, FileInfo? dtaFile, string defaultPlaylist, FileCollection collection,
            IReadOnlyDictionary<string, IniUpdateInfo> iniUpdateInfos, UltraStarChartFile? ultraStarChart = null,
            UltraStarChartFile? duetChart = null)
        {
            IniModifierCollection iniModifiers;
            DateTime? iniLastWrite = default;
            AbridgedFileInfo? dtaInfo = default;
            if (iniFile != null)
            {
                iniModifiers = SongIniHandler.ReadSongIniFile(iniFile.FullName);
                iniLastWrite = AbridgedFileInfo.NormalizedLastWrite(iniFile);
            }
            // No song.ini - fall back to a raw metadata dta (e.g. extracted straight from a CON pack)
            else if (dtaFile != null)
            {
                TryParseDTAModifiers(dtaFile, out iniModifiers);
                dtaInfo = new AbridgedFileInfo(dtaFile.Name, AbridgedFileInfo.NormalizedLastWrite(dtaFile));
            }
            else
            {
                iniModifiers = new();
            }

            string? shortname = iniModifiers.Extract("shortname", out string sn) ? sn : null;
            string? updateMidiPath = null;
            string? updateMoggPath = null;
            string? updateImagePath = null;
            var indices = RBAudio<int>.Empty;
            var panning = RBAudio<float>.Empty;
            DTAEntry? dta = null;
            if (shortname != null && iniUpdateInfos.TryGetValue(shortname, out var updateInfo))
            {
                updateMidiPath = updateInfo.MidiPath;
                updateMoggPath = updateInfo.MoggPath;
                updateImagePath = updateInfo.ImagePath;
                RBAudioCalculator.Calculate(in updateInfo.Dta, ref indices, ref panning);
                dta = updateInfo.Dta;
            }

            var ultraStar = UltraStarCacheTail.None;
            if (format == ChartFormat.UltraStar)
            {
                var harmonyChartLastWrite = duetChart is { } duet ? AbridgedFileInfo.NormalizedLastWrite(duet.File) : default;
                ultraStar = new UltraStarCacheTail(duetChart?.File.Name ?? string.Empty, in harmonyChartLastWrite,
                    AbridgedFileInfo.NormalizedLastWrite(new DirectoryInfo(directory)));
            }

            var entry = new UnpackedIniEntry(directory, AbridgedFileInfo.NormalizedLastWrite(chartInfo), in iniLastWrite, format,
                shortname, updateMidiPath, updateMoggPath, updateImagePath, dtaInfo, chartInfo.Name, in ultraStar)
            {
                _indices = indices,
                _panning = panning,
            };
            entry._metadata.Playlist = defaultPlaylist;

            using var ownedFile = ultraStarChart == null ? FixedArray.LoadFile(chartInfo.FullName) : null;
            var file = ultraStarChart?.Data ?? ownedFile!;

            var result = ScanChart(entry, file, iniModifiers, collection, ultraStarChart?.Header, duetChart);
            if (result != ScanResult.Success)
            {
                return new ScanUnexpected(result);
            }

            // Metadata declared in songs_updates.dta takes priority over the ini file, same as it
            // would for a CON-pack user, so this only runs after ScanChart has already filled
            // _metadata from the ini.
            if (dta != null)
            {
                IniDtaMetadataApplier.Apply(dta.Value, ref entry._metadata);
                (entry._parsedYear, entry._yearAsNumber) = ParseYear(entry._metadata.Year);
                entry.SetSortStrings();
            }

            return entry;
        }

        private static bool TryParseDTAModifiers(FileInfo dtaFile, out IniModifierCollection modifiers)
        {
            modifiers = new IniModifierCollection();
            try
            {
                using var dtaBytes = FixedArray.LoadFile(dtaFile.FullName);
                var container = YARGDTAReader.Create(dtaBytes);
                if (!YARGDTAReader.StartNode(ref container))
                {
                    return false;
                }

                string name = YARGDTAReader.GetNameOfNode(ref container, true);
                var dta = DTAEntry.Create(name, container);
                YARGDTAReader.EndNode(ref container);

                modifiers = DTAMetadataAdapter.BuildModifiers(name, dta);
                return true;
            }
            catch (Exception e)
            {
                YargLogger.LogException(e, $"Error while parsing metadata dta {dtaFile.FullName}!");
                return false;
            }
        }

        public static UnpackedIniEntry? TryDeserialize(string baseDirectory, ref FixedArrayStream stream, CacheReadStrings strings)
        {
            string directory = Path.Combine(baseDirectory, stream.ReadString());
            ref readonly var chart = ref CHART_FILE_TYPES[stream.ReadByte()];
            string chartFileName = stream.ReadString();
            var chartLastWrite = DateTime.FromBinary(stream.Read<long>(Endianness.Little));
            if (!AbridgedFileInfo.Validate(Path.Combine(directory, chartFileName), chartLastWrite))
            {
                return null;
            }

            string iniFile = Path.Combine(directory, "song.ini");
            DateTime? iniLastWrite = default;
            if (stream.ReadBoolean())
            {
                iniLastWrite = DateTime.FromBinary(stream.Read<long>(Endianness.Little));
                if (!AbridgedFileInfo.Validate(iniFile, iniLastWrite.Value))
                {
                    return null;
                }
            }
            else if (File.Exists(iniFile))
            {
                return null;
            }

            string? shortname = stream.ReadBoolean() ? stream.ReadString() : null;
            string? updateMidiPath = stream.ReadBoolean() ? stream.ReadString() : null;
            if (updateMidiPath != null && !File.Exists(updateMidiPath))
            {
                return null; // update mid vanished since cache was written — force rescan
            }

            string? updateMoggPath = stream.ReadBoolean() ? stream.ReadString() : null;
            if (updateMoggPath != null && !File.Exists(updateMoggPath))
            {
                return null; // update mogg vanished since cache was written — force rescan
            }

            string? updateImagePath = stream.ReadBoolean() ? stream.ReadString() : null;
            if (updateImagePath != null && !File.Exists(updateImagePath))
            {
                return null; // update image vanished since cache was written — force rescan
            }

            var indices = RBAudio<int>.Empty;
            var panning = RBAudio<float>.Empty;
            IniAudioSerializer.ReadAudio(ref indices, ref stream);
            IniAudioSerializer.ReadAudio(ref panning, ref stream);

            AbridgedFileInfo? dtaFile = default;
            if (stream.ReadBoolean())
            {
                dtaFile = new AbridgedFileInfo(ref stream);
                if (!AbridgedFileInfo.Validate(Path.Combine(directory, dtaFile.Value.FullName), dtaFile.Value.LastWriteTime))
                {
                    return null;
                }
            }
            else if (!iniLastWrite.HasValue && Directory.EnumerateFiles(directory).Any(file => file.EndsWith(".dta", StringComparison.OrdinalIgnoreCase)))
            {
                if (chart.Format != ChartFormat.UltraStar)
                {
                    return null; // A metadata dta showed up since this entry was cached
                }
            }

            var ultraStar = chart.Format == ChartFormat.UltraStar ? UltraStarCacheTail.Read(ref stream) : UltraStarCacheTail.None;
            if (chart.Format == ChartFormat.UltraStar && !ultraStar.IsStillValid(directory))
            {
                return null;
            }

            var entry = new UnpackedIniEntry(directory, in chartLastWrite, in iniLastWrite, chart.Format,
                shortname, updateMidiPath, updateMoggPath, updateImagePath, dtaFile, chartFileName, in ultraStar)
            {
                _indices = indices,
                _panning = panning,
            };
            entry.Deserialize(ref stream, strings);
            return entry;
        }

        public static UnpackedIniEntry ForceDeserialize(string baseDirectory, ref FixedArrayStream stream, CacheReadStrings strings)
        {
            string directory = Path.Combine(baseDirectory, stream.ReadString());
            ref readonly var chart = ref CHART_FILE_TYPES[stream.ReadByte()];
            string chartFileName = stream.ReadString();
            var chartLastWrite = DateTime.FromBinary(stream.Read<long>(Endianness.Little));
            DateTime? iniLastWrite = stream.ReadBoolean() ? DateTime.FromBinary(stream.Read<long>(Endianness.Little)) : default;
            string? shortname = stream.ReadBoolean() ? stream.ReadString() : null;
            string? updateMidiPath = stream.ReadBoolean() ? stream.ReadString() : null;
            string? updateMoggPath = stream.ReadBoolean() ? stream.ReadString() : null;
            string? updateImagePath = stream.ReadBoolean() ? stream.ReadString() : null;

            var indices = RBAudio<int>.Empty;
            var panning = RBAudio<float>.Empty;
            IniAudioSerializer.ReadAudio(ref indices, ref stream);
            IniAudioSerializer.ReadAudio(ref panning, ref stream);

            AbridgedFileInfo? dtaFile = stream.ReadBoolean() ? new AbridgedFileInfo(ref stream) : default;
            var ultraStar = chart.Format == ChartFormat.UltraStar ? UltraStarCacheTail.Read(ref stream) : UltraStarCacheTail.None;
            var entry = new UnpackedIniEntry(directory, in chartLastWrite, in iniLastWrite, chart.Format,
                shortname, updateMidiPath, updateMoggPath, updateImagePath, dtaFile, chartFileName, in ultraStar)
            {
                _indices = indices,
                _panning = panning,
            };
            entry.Deserialize(ref stream, strings);
            return entry;
        }
    }
}
