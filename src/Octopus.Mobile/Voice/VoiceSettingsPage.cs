using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;

namespace Octopus.Mobile.Voice;

/// <summary>Voice dictation engine selection, provider credentials/endpoint, language, and hotwords configuration page.</summary>
public sealed class VoiceSettingsPage : Component
{
    public MobileVoiceService? Voice { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var voice = Voice ?? MobileHost.Voice;
        var configFields = new List<Node>();

        if (voice.Engine == VoiceEngineKind.OpenAi)
        {
            configFields.Add(new TextField
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.VoiceBaseUrl),
                Value = voice.OpenAiEndpoint,
                ValueChanged = v => { voice.OpenAiEndpoint = v; if (IsMounted) Invalidate(); },
                Clearable = true,
            });
            configFields.Add(new TextField
            {
                Label = "API Key",
                Value = voice.OpenAiApiKey,
                ValueChanged = v => { voice.OpenAiApiKey = v; if (IsMounted) Invalidate(); },
                Clearable = true,
            });
            configFields.Add(new TextField
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.VoiceModel),
                Value = voice.OpenAiModel,
                ValueChanged = v => { voice.OpenAiModel = v; if (IsMounted) Invalidate(); },
                Clearable = true,
            });
        }
        else if (voice.Engine == VoiceEngineKind.Deepgram)
        {
            configFields.Add(new TextField
            {
                Label = "Deepgram API Key",
                Value = voice.DeepgramApiKey,
                ValueChanged = v => { voice.DeepgramApiKey = v; if (IsMounted) Invalidate(); },
                Clearable = true,
            });
            configFields.Add(new TextField
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.VoiceModel),
                Value = voice.DeepgramModel,
                ValueChanged = v => { voice.DeepgramModel = v; if (IsMounted) Invalidate(); },
                Clearable = true,
            });
        }
        else if (voice.Engine == VoiceEngineKind.AzureSpeech)
        {
            configFields.Add(new TextField
            {
                Label = "Azure Region",
                Value = voice.AzureSpeechRegion,
                ValueChanged = v => { voice.AzureSpeechRegion = v; if (IsMounted) Invalidate(); },
                Clearable = true,
            });
            configFields.Add(new TextField
            {
                Label = "Subscription Key",
                Value = voice.AzureSpeechKey,
                ValueChanged = v => { voice.AzureSpeechKey = v; if (IsMounted) Invalidate(); },
                Clearable = true,
            });
        }

        configFields.Add(new TextField
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.VoiceLanguage),
            Value = voice.Language,
            ValueChanged = v => { voice.Language = v; if (IsMounted) Invalidate(); },
            Clearable = true,
        });
        configFields.Add(new TextField
        {
            Label = "Hotwords",
            Value = voice.Hotwords,
            ValueChanged = v => { voice.Hotwords = v; if (IsMounted) Invalidate(); },
            Clearable = true,
        });

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.VoiceSettingsTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.VoiceSettingsTitle),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new RadioCards
                        {
                            Value = voice.Engine.ToString(),
                            ValueChanged = v =>
                            {
                                if (Enum.TryParse<VoiceEngineKind>(v, out var parsed))
                                {
                                    voice.Engine = parsed;
                                    if (IsMounted) Invalidate();
                                }
                            },
                            Options =
                            [
                                new MobileRadioCardOption(
                                    VoiceEngineKind.System.ToString(),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineSystem),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineSystemHint)),
                                new MobileRadioCardOption(
                                    VoiceEngineKind.OpenAi.ToString(),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineOpenAi),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineOpenAiHint)),
                                new MobileRadioCardOption(
                                    VoiceEngineKind.Deepgram.ToString(),
                                    "Deepgram",
                                    "Fast streaming & batch REST speech-to-text (nova-2)."),
                                new MobileRadioCardOption(
                                    VoiceEngineKind.AzureSpeech.ToString(),
                                    "Azure Speech",
                                    "Microsoft Cognitive Services Speech REST STT."),
                                new MobileRadioCardOption(
                                    VoiceEngineKind.OctopusCloud.ToString(),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineOctopus),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineOctopusHint)),
                                new MobileRadioCardOption(
                                    VoiceEngineKind.Aliyun.ToString(),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineAliyun),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineAliyunHint)),
                                new MobileRadioCardOption(
                                    VoiceEngineKind.Volcengine.ToString(),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineVolcengine),
                                    MobileLangResources.Get(MobileLangResourceKind.VoiceEngineVolcengineHint)),
                            ],
                        },
                        new Div
                        {
                            Class = "mob-card",
                            Children = [.. configFields],
                        },
                    ],
                },
            ],
        };
    }
}
