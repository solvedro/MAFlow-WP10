using System;
using MAFlow.Models;
using Windows.Data.Json;
using Xunit;

namespace MAFlow.Tests
{
    public class ModelsTests
    {
        [Fact]
        public void PlayerFromJson_DetectsThisDeviceAndSyncedGroupMaster()
        {
            var json = JsonObject.Parse(@"{
                ""player_id"": ""02:aa:bb:cc:dd:ee"",
                ""display_name"": ""Lumia 950 XL"",
                ""state"": ""playing"",
                ""volume_level"": 72,
                ""synced_to"": ""living_room_speaker"",
                ""elapsed_time"": 42.5,
                ""current_media"": {
                    ""title"": ""Bohemian Rhapsody"",
                    ""artist"": ""Queen"",
                    ""album"": ""A Night at the Opera"",
                    ""duration"": 354,
                    ""image_url"": ""/imageproxy/art.jpg""
                }
            }");

            var player = Player.FromJson(json, "02:aa:bb:cc:dd:ee", "Lumia 950 XL");

            Assert.Equal("02:aa:bb:cc:dd:ee", player.Id);
            Assert.Equal("Lumia 950 XL (This Device)", player.Name);
            Assert.True(player.IsThisDevice);
            Assert.True(player.IsPlaying);
            Assert.Equal(72, player.Volume);
            Assert.Equal("living_room_speaker", player.SyncedTo);
            Assert.Equal("living_room_speaker", player.ControlQueueId);
            Assert.Equal("Bohemian Rhapsody", player.Title);
            Assert.Equal("Queen", player.Artist);
            Assert.Equal(354, player.Duration);
            Assert.Equal(42.5, player.ElapsedTime);
        }

        [Fact]
        public void MergePlayerState_PreventsTransientZeroGlitchUnlessResetAllowed()
        {
            var initial = Player.FromJson(JsonObject.Parse(@"{
                ""player_id"": ""p1"",
                ""display_name"": ""Kitchen"",
                ""state"": ""playing"",
                ""elapsed_time"": 85.0,
                ""current_media"": {
                    ""title"": ""Track A"",
                    ""artist"": ""Artist 1"",
                    ""uri"": ""library://track/1"",
                    ""duration"": 200
                }
            }"));

            // Stale/transient 0.0 update during normal playback should NOT clobber 85s
            var transientZero = JsonObject.Parse(@"{
                ""player_id"": ""p1"",
                ""state"": ""playing"",
                ""elapsed_time"": 0.0
            }");

            var preserved = initial.MergePlayerState(transientZero, allowElapsedReset: false);
            Assert.Equal(85.0, preserved.ElapsedTime);

            // Explicit Previous / Restart skip (allowElapsedReset = true) MUST reset elapsed to 0.0
            var skippedRestart = initial.MergePlayerState(transientZero, allowElapsedReset: true);
            Assert.Equal(0.0, skippedRestart.ElapsedTime);
        }

        [Fact]
        public void MergeQueueData_ResetsElapsedOnNewTrackOrAllowedSkip()
        {
            var player = Player.FromJson(JsonObject.Parse(@"{
                ""player_id"": ""p1"",
                ""display_name"": ""Desk"",
                ""state"": ""playing"",
                ""elapsed_time"": 120.0,
                ""current_media"": {
                    ""title"": ""Song One"",
                    ""uri"": ""library://track/10"",
                    ""duration"": 180
                }
            }"));

            var nextTrackQueue = JsonObject.Parse(@"{
                ""queue_id"": ""p1"",
                ""state"": ""playing"",
                ""elapsed_time"": 0.0,
                ""repeat_mode"": ""all"",
                ""shuffle_enabled"": true,
                ""current_item"": {
                    ""name"": ""Song Two"",
                    ""uri"": ""library://track/11"",
                    ""duration"": 240,
                    ""media_item"": {
                        ""name"": ""Song Two"",
                        ""artists"": [{ ""name"": ""Band X"" }],
                        ""album"": { ""name"": ""Album Y"", ""item_id"": ""alb2"" }
                    }
                }
            }");

            var merged = player.MergeQueueData(nextTrackQueue, allowElapsedReset: false);
            Assert.Equal("Song Two", merged.Title);
            Assert.Equal("Band X", merged.Artist);
            Assert.Equal("Album Y", merged.Album);
            Assert.Equal(240, merged.Duration);
            Assert.Equal(0.0, merged.ElapsedTime);
            Assert.Equal("all", merged.RepeatMode);
            Assert.True(merged.ShuffleEnabled);

            // Now simulate restarting the SAME track with Previous when allowElapsedReset = true
            var sameTrackRestart = JsonObject.Parse(@"{
                ""queue_id"": ""p1"",
                ""state"": ""playing"",
                ""elapsed_time"": 0.0,
                ""current_item"": {
                    ""name"": ""Song Two"",
                    ""uri"": ""library://track/11"",
                    ""duration"": 240
                }
            }");
            merged.ElapsedTime = 55.0;
            var restarted = merged.MergeQueueData(sameTrackRestart, allowElapsedReset: true);
            Assert.Equal(0.0, restarted.ElapsedTime);
        }

        [Fact]
        public void GetEstimatedElapsed_PrefersLocalStreamPositionAndClampsToDuration()
        {
            var player = new Player
            {
                Id = "local",
                IsThisDevice = true,
                IsPlaying = true,
                ElapsedTime = 10.0,
                ElapsedTimeLastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - 5.0,
                Duration = 120.0
            };

            // Local MediaPlayer position (25,000 ms = 25s) takes priority when playing locally
            Assert.Equal(25.0, player.GetEstimatedElapsed(localIsPlaying: true, localPositionMs: 25000));

            // Clamped at Duration when local position slightly overshoots
            Assert.Equal(120.0, player.GetEstimatedElapsed(localIsPlaying: true, localPositionMs: 135000));

            // Remote paused returns exact ElapsedTime without advancing
            player.IsThisDevice = false;
            player.IsPlaying = false;
            Assert.Equal(10.0, player.GetEstimatedElapsed());
        }

        [Fact]
        public void MergePlayerState_PreservesDurationAndQueueSettingsWhenPlayerUpdateOmitsThem()
        {
            var current = Player.FromJson(JsonObject.Parse(@"{
                ""player_id"": ""p1"",
                ""display_name"": ""Lumia"",
                ""state"": ""playing"",
                ""repeat_mode"": ""all"",
                ""shuffle_enabled"": true,
                ""elapsed_time"": 64.0,
                ""current_item"": {
                    ""name"": ""Time"",
                    ""uri"": ""library://track/77"",
                    ""media_item"": {
                        ""name"": ""Time"",
                        ""duration"": 413
                    }
                }
            }"));

            Assert.Equal(413, current.Duration);

            // player_updated pushes current_media without duration/repeat/shuffle
            var partialPush = JsonObject.Parse(@"{
                ""player_id"": ""p1"",
                ""state"": ""playing"",
                ""elapsed_time"": 65.0,
                ""current_media"": {
                    ""title"": ""Time"",
                    ""artist"": ""Pink Floyd"",
                    ""image_url"": ""/imageproxy/time.jpg""
                }
            }");

            var merged = current.MergePlayerState(partialPush, allowElapsedReset: false);
            Assert.Equal(413, merged.Duration);
            Assert.Equal(65.0, merged.ElapsedTime);
            Assert.Equal("library://track/77", merged.Uri);
            Assert.Equal("all", merged.RepeatMode);
            Assert.True(merged.ShuffleEnabled);
        }

        [Fact]
        public void ShouldRestartOnPlay_DetectsIdleEndedOrNearEndTracks()
        {
            var idleEnded = new Player { State = "idle", IsPlaying = false, ElapsedTime = 0, Duration = 240 };
            Assert.True(idleEnded.ShouldRestartOnPlay());

            var pausedAtEnd = new Player { State = "paused", IsPlaying = false, ElapsedTime = 239.0, Duration = 240.0 };
            Assert.True(pausedAtEnd.ShouldRestartOnPlay());

            var pausedMidTrack = new Player { State = "paused", IsPlaying = false, ElapsedTime = 110.0, Duration = 240.0 };
            Assert.False(pausedMidTrack.ShouldRestartOnPlay());

            var playingTrack = new Player { State = "playing", IsPlaying = true, ElapsedTime = 240.0, Duration = 240.0 };
            Assert.False(playingTrack.ShouldRestartOnPlay(localMediaEnded: false));
            Assert.True(playingTrack.ShouldRestartOnPlay(localMediaEnded: true));
        }

        [Fact]
        public void AudioFormatInfo_PrefersStreamDetailsAndDescribesHiRes()
        {
            var item = JsonObject.Parse(@"{
                ""queue_item_id"": ""q1"",
                ""streamdetails"": { ""audio_format"": { ""content_type"": ""flac"", ""sample_rate"": 96000, ""bit_depth"": 24, ""bit_rate"": 2751 } },
                ""media_item"": { ""provider_mappings"": [ { ""audio_format"": { ""content_type"": ""mp3"", ""sample_rate"": 44100, ""bit_depth"": 16 } } ] }
            }");

            var format = AudioFormatInfo.FromQueueItem(item);

            Assert.Equal("FLAC", format.Codec);
            Assert.Equal(96000, format.SampleRate);
            Assert.Equal(24, format.BitDepth);
            Assert.Equal("FLAC \u00B7 24-bit / 96 kHz \u00B7 2751 kbps", format.Describe());
        }

        [Fact]
        public void AudioFormatInfo_FallsBackToTheFileAndHidesBitDepthForLossy()
        {
            var item = JsonObject.Parse(@"{
                ""media_item"": { ""provider_mappings"": [
                    { ""audio_format"": { ""content_type"": ""?"" } },
                    { ""audio_format"": { ""content_type"": ""mp3"", ""sample_rate"": 44100, ""bit_depth"": 16, ""bit_rate"": 320 } } ] }
            }");

            var format = AudioFormatInfo.FromQueueItem(item);

            Assert.Equal("MP3 \u00B7 44.1 kHz \u00B7 320 kbps", format.Describe());
        }

        [Fact]
        public void AudioFormatInfo_UsesCodecTypeInsideAnM4aContainer()
        {
            var item = JsonObject.Parse(@"{
                ""streamdetails"": { ""audio_format"": { ""content_type"": ""m4a"", ""codec_type"": ""alac"", ""sample_rate"": 44100, ""bit_depth"": 16 } }
            }");

            Assert.Equal("ALAC \u00B7 16-bit / 44.1 kHz", AudioFormatInfo.FromQueueItem(item).Describe());
            Assert.Null(AudioFormatInfo.FromQueueItem(JsonObject.Parse(@"{ ""name"": ""no format"" }")));
        }

        [Fact]
        public void MergeQueueData_KeepsFormatForSameTrackAndClearsItForANewOne()
        {
            var player = new Player { CurrentQueueItemId = "q1",
                SourceFormat = new AudioFormatInfo { Codec = "FLAC", SampleRate = 96000, BitDepth = 24 } };

            var sameTrack = player.MergeQueueData(JsonObject.Parse(@"{ ""current_item"": { ""queue_item_id"": ""q1"" } }"));
            Assert.Equal(96000, sameTrack.SourceFormat.SampleRate);

            var newTrack = player.MergeQueueData(JsonObject.Parse(@"{ ""current_item"": { ""queue_item_id"": ""q2"" } }"));
            Assert.Null(newTrack.SourceFormat);
        }
    }
}
