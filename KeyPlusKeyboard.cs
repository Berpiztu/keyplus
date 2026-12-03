using Android.App;
using Android.Content;
using Android.InputMethodServices;
using Android.Widget;
using Android.Runtime;
using Android.Views;
using Android.Views.InputMethods;
using Keycode = Android.Views.Keycode;

[assembly: UsesPermission(Berpiztu.KeyPlus.ScreenshotWatcher.Permission)]

namespace Berpiztu.KeyPlus;

/// <summary>
/// Berpiztu AI Keyboard: the <see cref="KeyPanel"/> as a keyboard of its
/// own, chosen in Android's keyboard list, on any Android. A headset
/// (Android XR) keeps the popup's window in front of the user's head, but
/// lets the user place a keyboard. The panel types straight into the editor; ABC is the whole
/// keyboard and Keys the strip's. Android sets where it stands and its width,
/// so ⤓ does not dock it; A− and A+ size the labels, ▭ makes it two rows,
/// – folds it into the ⌨ icon, and ⚙, in ✕'s place, shows its settings in
/// the keys' place, as Gboard does: on a phone Mover and Redimensionar (a
/// frame over the keyboard, <see cref="KeyboardFrame"/>), Modo normal, docked
/// at the bottom as wide as the screen, or Modo ventana, a window of its own
/// over the app, and the keyboard picker. Place and size are kept per screen
/// and mode, as the popup keeps them. It is a product of its own
/// (-p:KeyPlusProduct=Keyboard); the popup is the other.
/// </summary>
[Service(Name = "ai.berpiztu.keyboard.KeyPlusKeyboard", Label = "@string/keyboard_label",
    Permission = "android.permission.BIND_INPUT_METHOD", Exported = true)]
[IntentFilter(["android.view.InputMethod"])]
[MetaData("android.view.im", Resource = "@xml/keyplus_keyboard")]
public sealed class KeyPlusKeyboard : InputMethodService
{
    private KeyPanel? panel;
    private PanelPlacement? placed;

    /// <summary>The keys' size and the keyboard's height when a grip's drag started.</summary>
    private (float Scale, int Height) resizeStart;

    /// <summary>
    /// Off a headset, what the keyboard's window holds: the keyboard
    /// (<see cref="box"/>), at the bottom, or, in Modo ventana, anywhere in a
    /// room as tall as the screen, the app's touches passing through it
    /// (<see cref="OnComputeInsets"/>).
    /// </summary>
    private FrameLayout? container;

    /// <summary>The keys, and over them, while Mover or Redimensionar is on, the <see cref="frame"/>.</summary>
    private FrameLayout? box;

    /// <summary>Docked, the keyboard's ground, as wide as the screen, behind the keys and under them: beside keys made narrower, as far as Mover raised them, and the navigation bar's room.</summary>
    private View? ground;
    private KeyboardFrame? frame;

    /// <summary>Where the keyboard stood and how large it was when a drag on the frame or the title bar started.</summary>
    private (int X, int Y, int Width, int Lift, float Scale, int Height) adjustStart;

    /// <summary>The keyboard's place and size as Mover or Redimensionar found it, for Cancelar.</summary>
    private (int X, int Y, int Width, float Scale, int Lift, int DockedX, int DockedWidth) frameStart;

    /// <summary>The texts copied lately, which 📋 lists.</summary>
    private ClipboardHistory? clipboard;
    private ClipboardManager? clipboardManager;

    /// <summary>Brings each new screenshot into the copied list, once the user lets the keyboard read the photos.</summary>
    private ScreenshotWatcher? screenshots;

    /// <summary>Whether this process writes its errors and its slow moments to the log already: once, for the keyboard may be made again.</summary>
    private static bool logWatching;

    public override void OnCreate()
    {
        base.OnCreate();
        if (!logWatching)
        {
            logWatching = true;

            // An error that ends the keyboard written to the log first, for Android's own report is gone in minutes.
            AndroidEnvironment.UnhandledExceptionRaiser += (_, e) => Log.Error("Ended by an error", e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error($"Ended by an error: {e.ExceptionObject}");
            TaskScheduler.UnobservedTaskException += (_, e) => Log.Error("An error no one waited for", e.Exception);

            // A key felt slow found in the log: the main thread watched.
            var main = new Android.OS.Handler(Android.OS.Looper.MainLooper!);
            Stall.Watch(answer => main.Post(answer));
        }

        // Sounds a dictation silenced and a keyboard that ended before giving them back left so.
        VoicePreferences.GiveSoundsBack(this);
        KeyPlusPreferences.SplitLayoutsOnce(this);
        clipboard = new ClipboardHistory(this);
        clipboardManager = (ClipboardManager?)GetSystemService(ClipboardService);
        if (clipboardManager is not null)
        {
            clipboardManager.PrimaryClipChanged += OnCopied;
        }

        screenshots = new ScreenshotWatcher(this, clipboard);
        screenshots.Start();

        // The PC designs each screen kept before the list of keyboards, made keyboards of it once.
        Keyboards.MoveDesignsOnce(this);

        // FUTO Swipe and its word list, loaded once, away from the main thread, with the personal dictionary.
        personal = new PersonalWords(Path.Combine(FilesDir!.AbsolutePath, PersonalWords.FileName));
        personal.Reload();
        swipeTyping = new SwipeTyping(this, language => personal.Words(language.Code));
        spelling = new SpellingEngine(personal, code => LanguageChoices.Applied(this, code),
            () => LanguageChoices.SpellingIn(this, StandardKeys.Spanish.Code).Wikipedia,
            () => Assets!.Open(CommonErrors.OwnList), message => Log.Warning(message));
        spelling.FixesFound += (_, _) => panel?.OfferWords();
        context = new(() => ContextModelOf(contextLanguage),
            () => ContextModelOf(contextLanguage) is { } name
                ? ContextCorrector.Load(System.IO.Path.Combine(KeyPlusPreferences.CorrectorsFolder(this), name))
                : null,
            old => old.Dispose());

        MenuWatchService.MenuOpened += AvoidMenu;
        MenuWatchService.MenuClosed += MenuGone;
    }

    /// <summary>Words swiped over the letters, on a phone.</summary>
    private SwipeTyping? swipeTyping;

    /// <summary>The personal dictionary and the words chosen for swipes (<see cref="PersonalWords"/>), shared with the app's settings through their file.</summary>
    private PersonalWords personal = null!;

    /// <summary>How far back the field is read for the word being typed.</summary>
    private const int WordReach = 48;

    /// <summary>How far back the field is read for the sentence being typed (Spelling's sentence closed with ? or !).</summary>
    private const int SentenceReach = 240;

    /// <summary>What the keyboard knows of words as they are typed (<see cref="SpellingEngine"/>), shared with Windows: the words offered, whether a word is one, what it may have meant.</summary>
    private SpellingEngine spelling = null!;

    /// <summary>The context model of the language typed in (its Spelling's), loaded as the keyboard opens and again once the language or its model changes; only one in memory.</summary>
    private Loaded<ContextCorrector> context = null!;

    /// <summary>The language whose context model is loaded: the one typed in, as it was last prepared.</summary>
    private string? contextLanguage;

    /// <summary>A language's context model as the keyboard applies it: none with Spelling off.</summary>
    /// <summary>What the context model last gave, with its percentages, for the Percentage for bold.</summary>
    private IReadOnlyList<(string Word, double Probability)> lastScored = [];

    private string? ContextModelOf(string? language) => language is null ? null : LanguageChoices.Applied(this, language).Context;

    /// <summary>Swipes read as words; whether a language is swiped in is its own (its Glide typing, <see cref="LanguageChoices.Glides"/>).</summary>
    private Func<KeyPanel.SwipePath, Task<IReadOnlyList<string>>>? SwipeOn() => swipeTyping is { } swiping ? swiping.Words : null;

    /// <summary>
    /// Whether the keyboard shows for the field: as Android decides (not
    /// while a hardware keyboard is in), and never while the app's settings
    /// have it off, for another keyboard in use; still the keyboard in use,
    /// what a hardware keyboard types goes through it.
    /// </summary>
    public override bool OnEvaluateInputViewShown()
    {
        var kept = KeyPlusPreferences.Global(this);
        return base.OnEvaluateInputViewShown()
            && (kept.GetBoolean(KeyPlusPreferences.ShowKeyboardKey, true) || kept.GetBoolean(KeyPlusPreferences.KeyboardIconKey, true));
    }

    /// <summary>
    /// Its field let it go (Enter, the focus elsewhere): hidden, made its ⌨
    /// icon, or kept on screen, as the app's settings say (Al perder el foco);
    /// hidden all the same when the user asks, with ∨ or Back.
    /// </summary>
    public override void HideWindow()
    {
        var asked = hideAsked;
        hideAsked = false;
        var choice = KeyPlusPreferences.Global(this).GetString(KeyPlusPreferences.FocusLostKey, KeyPlusPreferences.FocusLostHide);
        if (!asked && choice != KeyPlusPreferences.FocusLostHide)
        {
            Log.Detail($"Its field let it go: kept on screen ({choice})");
            if (choice == KeyPlusPreferences.FocusLostIcon)
            {
                panel?.ShowAsIcon(true);
                iconAsFieldLeft = true;
            }

            return;
        }

        base.HideWindow();
    }

    /// <summary>The keyboard became its icon as its field let it go: the next field opens it whole again.</summary>
    private bool iconAsFieldLeft;

    /// <summary>The user asked the keyboard to hide (∨, Back), which it does even while it stays on screen as its field lets it go.</summary>
    private bool hideAsked;

    public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        if (keyCode == Keycode.Back && IsInputViewShown)
        {
            hideAsked = true;
        }

        return base.OnKeyDown(keyCode, e);
    }

    /// <summary>The keyboard opening: the screenshots watched, if the user has let it read the photos since.</summary>
    /// <summary>
    /// Everything a language has turned on loaded at once, the owner's, as
    /// the keyboard opens and as the language changes, not at its first use:
    /// its Spelling's dictionary, misspellings and accent model, its word
    /// list, and, with Glide typing on in it, FUTO Swipe's engine and its trie.
    /// </summary>
    private void PrepareLanguage(StandardLanguage language)
    {
        spelling.Prepare(language);
        contextLanguage = language.Code;
        if (ContextModelOf(language.Code) is not null)
        {
            _ = context.Async();
        }
        else if (context.Release())
        {
            Log.Write($"Spelling: the context model let go, none on in {language.Code}");
        }
        if (LanguageChoices.GlideOn(this))
        {
            swipeTyping?.Prepare(language);
        }
    }

    /// <summary>The caret moved (a key typed, a tap in the text): Shift on where a sentence begins; an account's field's text kept, to be learnt as it is left.</summary>
    public override void OnUpdateSelection(int oldSelStart, int oldSelEnd, int newSelStart, int newSelEnd, int candidatesStart, int candidatesEnd)
    {
        base.OnUpdateSelection(oldSelStart, oldSelEnd, newSelStart, newSelEnd, candidatesStart, candidatesEnd);
        selection = (Math.Min(newSelStart, newSelEnd), Math.Max(newSelStart, newSelEnd));
        SentenceShift();
        if (accountField && CurrentInputConnection is { } field)
        {
            accountText = (field.GetTextBeforeCursor(AddressReach, 0)?.ToString() ?? "") + (field.GetTextAfterCursor(AddressReach, 0)?.ToString() ?? "");
        }
    }

    /// <summary>
    /// The kind of field typed in, as Android's field tells it: Estándar suits
    /// it (<see cref="StandardField"/>); an e-mail address's, or one named or
    /// hinted as a user's or an account's, offers the addresses the
    /// dictionary has and keeps the one typed as it is left; a password's,
    /// a number's or an address's is neither corrected nor offered words.
    /// </summary>
    private void TakeField(Android.Views.InputMethods.EditorInfo? info)
    {
        var type = info?.InputType ?? Android.Text.InputTypes.ClassText;
        var kind = type & Android.Text.InputTypes.MaskClass;
        var variation = type & Android.Text.InputTypes.MaskVariation;
        fieldKind = kind switch
        {
            Android.Text.InputTypes.ClassNumber or Android.Text.InputTypes.ClassPhone or Android.Text.InputTypes.ClassDatetime => StandardField.Number,
            Android.Text.InputTypes.ClassText when variation == Android.Text.InputTypes.TextVariationUri => StandardField.Web,
            Android.Text.InputTypes.ClassText when variation is Android.Text.InputTypes.TextVariationEmailAddress or Android.Text.InputTypes.TextVariationWebEmailAddress => StandardField.Email,
            _ => StandardField.Text,
        };
        secretField = (kind == Android.Text.InputTypes.ClassText && variation is Android.Text.InputTypes.TextVariationPassword
                or Android.Text.InputTypes.TextVariationWebPassword or Android.Text.InputTypes.TextVariationVisiblePassword)
            || (kind == Android.Text.InputTypes.ClassNumber && variation == Android.Text.InputTypes.NumberVariationPassword);
        var named = $"{info?.HintText} {info?.FieldName}";
        accountField = !secretField && (fieldKind == StandardField.Email
            || (fieldKind == StandardField.Text && System.Text.RegularExpressions.Regex.IsMatch(named, AccountWords, System.Text.RegularExpressions.RegexOptions.IgnoreCase)));
        accountText = "";
        // Where Autocorrect may write by itself, as Gboard's base, AOSP's LatinIME (InputAttributes, at the revision the
        // word lists are taken from), decides it (the owner, 2026-11-01: "as Gboard"): text with suggestions shown (no
        // password, e-mail, web address, filter, no-suggestions or auto-complete field), the app asking for corrections
        // (its auto-correct flag) or the field of many lines, a web page's field only with that flag.
        var autoCorrectFlag = (type & Android.Text.InputTypes.TextFlagAutoCorrect) != 0;
        documentField = WordsField && kind == Android.Text.InputTypes.ClassText && !secretField
            && variation is not (Android.Text.InputTypes.TextVariationEmailAddress or Android.Text.InputTypes.TextVariationWebEmailAddress
                or Android.Text.InputTypes.TextVariationUri or Android.Text.InputTypes.TextVariationFilter)
            && (type & (Android.Text.InputTypes.TextFlagNoSuggestions | Android.Text.InputTypes.TextFlagAutoComplete)) == 0
            && !(variation == Android.Text.InputTypes.TextVariationWebEditText && !autoCorrectFlag)
            && (autoCorrectFlag || (type & Android.Text.InputTypes.TextFlagMultiLine) != 0);
        panel?.FieldIs(fieldKind);
        if (panel is not null)
        {
            panel.InDocument = documentField;
        }
    }

    /// <summary>What names a user's or an account's field, in its hint or its name, in English or Spanish.</summary>
    private const string AccountWords = "user|usuario|login|e-?mail|correo|account|cuenta";

    /// <summary>How much of an account's field is read either side of the caret: an address at most.</summary>
    private const int AddressReach = 320;

    private StandardField fieldKind;
    private bool secretField;

    /// <summary>Whether the field is surely a document's (<see cref="TakeField"/>): only there does Autocorrect write by itself.</summary>
    private bool documentField;
    private bool accountField;
    private string accountText = "";

    /// <summary>Whether the field typed in is corrected and offered the words being typed: ordinary text alone, never a password, a number or an address.</summary>
    private bool WordsField => fieldKind == StandardField.Text && !secretField && !accountField;

    /// <summary>An account's field left: the address typed in it kept in the dictionary (Keep the e-mail addresses I type), once.</summary>
    private void LearnAddress()
    {
        var typed = accountText.Trim();
        accountText = "";
        if (!accountField || !KeyPlusPreferences.Global(this).GetBoolean(KeyPlusPreferences.LearnEmailsKey, true)
            || !System.Text.RegularExpressions.Regex.IsMatch(typed, @"^[^@\s]+@[^@\s]+\.[^@\s]+$")
            || Addresses("").Contains(typed, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        personal.Add(PersonalWords.Shared, typed);
        Log.Write("Dictionary: an e-mail address typed in an account's field kept");
    }

    /// <summary>The e-mail addresses the dictionary has, every language's, those starting as the one typed.</summary>
    private IReadOnlyList<string> Addresses(string typed) => personal.AddressesStarting(typed);

    /// <summary>The field's selection as Android last told it, its start and end.</summary>
    private (int Start, int End) selection;

    /// <summary>
    /// Shift tapped twice with text selected, the owner's: the selection
    /// turned to the next case, all in capitals, then in small letters, then
    /// its first letter a capital, and round again, from the one it is in
    /// now (in another, capitals first); it stays selected, to turn again.
    /// False where nothing is selected.
    /// </summary>
    private bool TurnSelectionCase()
    {
        if (CurrentInputConnection is not { } field || selection.End <= selection.Start
            || field.GetSelectedTextFormatted(0)?.ToString() is not { Length: > 0 } selected)
        {
            return false;
        }

        var turned = StandardKeys.NextCase(selected, new System.Globalization.CultureInfo(KeyPlusPreferences.Language(this).Locale));
        field.BeginBatchEdit();
        field.CommitText(turned, 1);
        field.SetSelection(selection.Start, selection.Start + turned.Length);
        field.EndBatchEdit();
        return true;
    }

    /// <summary>
    /// Spelling's Capital at the start of a sentence, on: Shift on by itself
    /// where the field says a sentence begins, as Gboard's; Android's own
    /// reading of it (after . ? or ! and a space, a new line, the field's
    /// start), only in a field that asks for capitals there (CAP_SENTENCES:
    /// never an address, a password or a number) and is a document's
    /// (Autocorrect's own rule), and only while Spelling is on: off, nothing
    /// is corrected, a sentence's capital neither.
    /// </summary>
    private void SentenceShift()
    {
        if (panel is null || CurrentInputEditorInfo is not { } info)
        {
            return;
        }

        var on = KeyPlusPreferences.Global(this).GetBoolean(KeyPlusPreferences.CapitalizeSentencesKey, false) && LanguageChoices.SpellingOn(this);
        panel.SentenceStart(on && documentField && CurrentInputConnection?.GetCursorCapsMode((Android.Text.CapitalizationMode)(int)info.InputType) is { } mode && mode != 0);
    }

    public override void OnStartInputView(Android.Views.InputMethods.EditorInfo? info, bool restarting)
    {
        base.OnStartInputView(info, restarting);
        ForgetSpoken("the field started again");
        // Once a day at most: the keyboard's process lives for days.
        AndroidUpdates.CheckInBackground(this);
        // The app's Dictionary may have changed the words: swiping reads them again.
        if (personal.Reload())
        {
            swipeTyping?.Forget();
        }

        InAppColors(info?.PackageName);
        panel?.FitLabels();
        if (panel is not null && !OnHeadset)
        {
            panel.ReadSettings();
            panel.Swiping = SwipeOn();
            panel.ForgetTyping();
            panel.EndEmojiSearch();
            spelling.Forget();
            PrepareLanguage(KeyPlusPreferences.Language(this));
            TakeEdited();
            panel.GridTiles = GridTiles();
            panel.PreviewAgain();
            TakeField(info);
            SentenceShift();

            // Not shown, for another keyboard in use: its ⌨ icon in its place, which a tap opens. Made its
            // icon as the last field let it go, whole again for this one.
            if (!KeyPlusPreferences.Global(this).GetBoolean(KeyPlusPreferences.ShowKeyboardKey, true))
            {
                panel.ShowAsIcon(true);
            }
            else if (iconAsFieldLeft)
            {
                panel.ShowAsIcon(false);
            }

            iconAsFieldLeft = false;

            // The caret's place on the screen, now and as it moves, for a keyboard in a window to keep clear of it.
            var followed = CurrentInputConnection?.RequestCursorUpdates((int)(CursorUpdate.Immediate | CursorUpdate.Monitor)) == true;
            caretSkipLogged = null;
            Log.Detail($"Field of {info?.PackageName}: its caret {(followed ? "followed" : "not told by the app")}");
        }

        screenshots?.Start();
    }

    public override void OnDestroy()
    {
        if (clipboardManager is not null)
        {
            clipboardManager.PrimaryClipChanged -= OnCopied;
        }

        screenshots?.Stop();
        dictation?.Dispose();
        MenuWatchService.MenuOpened -= AvoidMenu;
        MenuWatchService.MenuClosed -= MenuGone;
        base.OnDestroy();
    }

    /// <summary>🎤's dictation going on: by Android's own recognizer (Local) or ia-voice at an address, as Escribir por voz says.</summary>
    private IDictation? dictation;
    private bool transcribing;

    /// <summary>The space a dictation's words need before them: none after a space or nothing.</summary>
    private string? spokenLead;

    /// <summary>The field's text was sent while a dictation was stopping: its last words are not written again.</summary>
    private bool sentWhileStopping;

    /// <summary>The chosen service being asked whether it answers, before listening: 🎤 again waits for it.</summary>
    private bool asking;

    /// <summary>
    /// 🎤 tapped: a dictation started, its words written in the field as they
    /// are heard (Android's composing text, underlined as Gboard's), or the
    /// one going on stopped and its words written for good. Without the
    /// microphone's permission, the app asks for it. The local network's or
    /// the remote service not answering (no network, the server down),
    /// Android's own recognizer listens instead, and says so.
    /// </summary>
    private async void Dictate()
    {
        if (transcribing || asking)
        {
            return;
        }

        if (dictation is { Recording: true })
        {
            EndDictation();
            return;
        }

        if (CheckSelfPermission(Android.Manifest.Permission.RecordAudio) != Android.Content.PM.Permission.Granted)
        {
            Toast.MakeText(this, Resource.String.voice_permission_asked, ToastLength.Long)!.Show();
            StartActivity(new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask).PutExtra(MainActivity.AskMicrophoneExtra, true));
            return;
        }

        var locale = panel?.DictationLocale ?? StandardKeys.Spanish.Locale;
        var local = VoicePreferences.Local(this);
        if (!local)
        {
            asking = true;
            var answers = await VoiceTyping.Answers(VoicePreferences.Options(this, locale).Service);
            asking = false;
            if (!answers)
            {
                Log.Warning($"Voice typing: {VoicePreferences.Choice(this)} did not answer, so Android's recognizer listens");
                Notice(Resource.String.voice_fallback_local);
                local = true;
            }
        }

        dictation?.Dispose();
        IDictation made;
        VoiceOptions options;
        if (local)
        {
            var speech = new AndroidSpeech(this, Log.Write);
            if (!speech.Available)
            {
                Notice(Resource.String.voice_unavailable);
                return;
            }

            made = speech;
            options = new VoiceOptions(VoicePreferences.AutoStop(this), VoicePreferences.Silence(this), 1, "", "", "", locale);
        }
        else
        {
            made = new VoiceTyping(new AndroidMicrophone(this), message => Log.Warning(message));
            options = VoicePreferences.Options(this, locale);
        }

        made.Level += level =>
        {
            if (dictation == made && made.Recording)
            {
                panel?.ShowListening(true, level, made.Speaking);
            }
        };
        made.Partial += text =>
        {
            if (dictation != made || !made.Recording)
            {
                return;
            }

            var said = VoiceCommands.Apply(text, locale, open: true, spokenCase);
            spokenCaseNow = said.Case;
#if DEBUG
            // A Debug build alone: what was heard with a command in it, to learn how the recognizer writes them.
            // The last utterance alone, whole: a command whose keyword the recognizer lost has no "comando" to tell it by.
            var last = text[(text.LastIndexOf(VoiceCommands.UtteranceBreak, StringComparison.Ordinal) + 1)..].Trim();
            if (last != heardLogged)
            {
                heardLogged = last;
                Log.Write($"Voice typing (Debug build only): heard \"{last}\"");
            }
#endif

            // Nothing to write and nothing of the dictation's written: the field is left alone, for writing nothing
            // over what a command selected would delete it.
            if (said.Text.Length > 0 || spokenShown)
            {
                if (selectedByCommand && !spokenShown)
                {
                    // Words after a command's selection go after it, never in its place: a command not understood,
                    // written as words, deleted all that was selected.
                    selectedByCommand = false;
                    if (CurrentInputConnection?.GetExtractedText(new Android.Views.InputMethods.ExtractedTextRequest(), 0) is { } held)
                    {
                        var end = held.StartOffset + Math.Max(held.SelectionStart, held.SelectionEnd);
                        CurrentInputConnection.SetSelection(end, end);
                        spokenLead = null;
                    }
                }

                CurrentInputConnection?.SetComposingText(WithLead(said.Text), 1);
                spokenShown = said.Text.Length > 0;
            }

            SayUnderstood(said);
            CommandsSaid(said, locale);
        };
        made.Silence += EndDictation;
        spokenLead = null;
        spokenLocale = locale;
        ForgetCommands();
        Lead();
        try
        {
            made.Start(options);
        }
        catch (Exception none) when (none is InvalidOperationException or Java.Lang.Exception)
        {
            Log.Warning($"The microphone could not listen", none);
            Notice(Resource.String.voice_no_microphone);
            made.Dispose();
            return;
        }

        dictation = made;
        selectedByCommand = false;
        spokenCase = spokenCaseNow = VoiceCase.AsHeard;
        Log.Write($"Voice typing: listening by {(local ? "Android's recognizer" : VoicePreferences.Choice(this))}, {(options.AutoStop ? $"stopping after {options.SilenceSeconds} s of silence" : "until the microphone is tapped")}");
        panel?.ShowListening(true, 0);
    }

    /// <summary>The space the words heard need before them, read from the field the first time it is asked after a dictation starts or starts afresh.</summary>
    private string Lead()
    {
        if (spokenLead is null)
        {
            var before = CurrentInputConnection?.GetTextBeforeCursor(1, 0)?.ToString();
            spokenLead = string.IsNullOrEmpty(before) || char.IsWhiteSpace(before[^1]) ? "" : " ";
        }

        return spokenLead;
    }

    /// <summary>A dictation's text as it is written: the space it needs before it, unless it starts with something written against what is there (a mark, a new line).</summary>
    private string WithLead(string text) => text.Length == 0 || VoiceCommands.StartsAttached(text) ? text : Lead() + text;

    /// <summary>The language the dictation going on is heard in, by its locale: its commands' marks and Help's list.</summary>
    private string spokenLocale = StandardKeys.Spanish.Locale;

    /// <summary>How long a dictation's commands for the keyboard (send, stop, help) must stand as heard before they are done: the recognizer changes its last words while they are being said.</summary>
    private const int CommandStandsMs = 700;

    /// <summary>How much of the field before the caret is read to find the word or the sentence a command deletes.</summary>
    private const int DeleteReach = 1000;

    private readonly Android.OS.Handler commandsHandler = new(Android.OS.Looper.MainLooper!);

    /// <summary>The commands for the keyboard the dictation going on holds, as last heard, how many of them were done already, and how many were waited on.</summary>
    private IReadOnlyList<VoiceAction> commandsHeard = [];
    private int commandsDone;
    private int commandsWaited;

    /// <summary>Whether the dictation going on has words of its own written in the field (its composing text).</summary>
    private bool spokenShown;

    /// <summary>How the dictation going on writes its words from its start, or from where it last started afresh (capitals or small letters asked for before then), and how it is writing them now.</summary>
    private VoiceCase spokenCase;
    private VoiceCase spokenCaseNow;

    /// <summary>A command of the dictation going on selected text that is still selected for all the keyboard knows: its next words are written after it.</summary>
    private bool selectedByCommand;

#if DEBUG
    /// <summary>What was last written in the log as heard, in a Debug build.</summary>
    private string heardLogged = "";
#endif

    /// <summary>A dictation starting, or starting afresh: no command of its own heard or done yet, and no words of its own written.</summary>
    private void ForgetCommands()
    {
        spokenShown = false;
        understoodSaid = "";
        understoodCount = 0;
        commandsHandler.RemoveCallbacksAndMessages(null);
        commandsHeard = [];
        commandsDone = 0;
        commandsWaited = 0;
    }

    /// <summary>
    /// The commands for the keyboard in the words heard so far: a new one is
    /// done once, when it has stood as heard for <see cref="CommandStandsMs"/>;
    /// the words are read again whole each time, so those done before are
    /// still there and are not done again.
    /// </summary>
    private void CommandsSaid(Spoken said, string locale)
    {
        commandsHeard = said.Actions;
        if (said.Actions.Count == commandsWaited)
        {
            return;
        }

        commandsWaited = said.Actions.Count;
        commandsHandler.RemoveCallbacksAndMessages(null);
        if (commandsWaited > commandsDone)
        {
            commandsHandler.PostDelayed(() => DoCommands(locale), CommandStandsMs);
        }
    }

    private void DoCommands(string locale)
    {
        if (dictation is not { Recording: true } || transcribing)
        {
            return;
        }

        var asked = commandsHeard.Skip(commandsDone).ToArray();
        commandsDone = commandsHeard.Count;
        foreach (var action in asked)
        {
            Log.Write($"Voice typing: command {action}");
            switch (action)
            {
                case VoiceAction.Send:
                    // Enter starts the dictation afresh, its commands with it: those said after it are heard anew.
                    PerformEnter();
                    return;
                case VoiceAction.Stop:
                    EndDictation();
                    return;
                case VoiceAction.Help:
                    panel?.ShowVoiceHelp(VoiceCommands.HelpTitle(locale), VoiceCommands.Help(locale));
                    break;
                case VoiceAction.DeleteWord:
                    DeleteBefore(sentence: false);
                    break;
                case VoiceAction.DeleteSentence:
                    DeleteBefore(sentence: true);
                    break;
                case VoiceAction.SelectAll:
                    Select(paragraph: false);
                    break;
                case VoiceAction.SelectParagraph:
                    Select(paragraph: true);
                    break;
                case VoiceAction.DeleteSelection:
                    if (CurrentInputConnection is { } field && field.GetSelectedText(0) is { } chosen && chosen.Length > 0)
                    {
                        field.CommitText("", 1);
                    }

                    break;
                case VoiceAction.Copy:
                    CurrentInputConnection?.PerformContextMenuAction(Android.Resource.Id.Copy);
                    break;
                case VoiceAction.Cut:
                    AfreshForCommand();
                    CurrentInputConnection?.PerformContextMenuAction(Android.Resource.Id.Cut);
                    break;
                case VoiceAction.Paste:
                    AfreshForCommand();
                    CurrentInputConnection?.PerformContextMenuAction(Android.Resource.Id.Paste);
                    break;
                case VoiceAction.GoEnd:
                    GoTo(end: true);
                    break;
                case VoiceAction.GoStart:
                    GoTo(end: false);
                    break;
                case VoiceAction.Spelling:
                    CorrectSelected();
                    break;
                case VoiceAction.Grammar:
                    MarkGrammar();
                    break;
                case VoiceAction.SelectionCase:
                    // Text selected: its case turned, as Shift tapped twice does, and the words after it written as before the command.
                    if ((CurrentInputConnection?.GetSelectedText(0)?.Length ?? 0) > 0)
                    {
                        var before = spokenCase;
                        AfreshForCommand();
                        spokenCase = spokenCaseNow = before;
                        TurnSelectionCase();
                    }

                    break;
                case VoiceAction.Undo:
                    AfreshForCommand();
                    selectedByCommand = false;
                    if (!TakeCorrectionBack())
                    {
                        PressKey(Keycode.Z, MetaKeyStates.CtrlOn | MetaKeyStates.CtrlLeftOn);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// A command that selects or changes the field's text by itself (select,
    /// cut, paste): the dictation's words so far are written for good first
    /// and it starts afresh, keeping what was said after the command, so its
    /// next words neither move the caret off a selection nor write over what
    /// the command did, nor the command's own again.
    /// </summary>
    private void AfreshForCommand()
    {
        CurrentInputConnection?.FinishComposingText();
        dictation?.Forget(keepUnread: true);
        ForgetCommands();
        spokenCase = spokenCaseNow;
        spokenLead = null;
    }

    /// <summary>A sentence as what corrects the language writes it, away from the keyboard's thread: Android's own spell checker where it is the one chosen (its misspellings as its first suggestion), else its context model where it is on (one loaded for another language is not used), else the accent model; none where none of them is there.</summary>
    private async Task<string?> CorrectedSentence(StandardLanguage language, string sentence)
    {
        var corrected = LanguageChoices.Applied(this, language.Code).System ? await CorrectedBySystem(language, sentence)
            : ContextModelOf(language.Code) is { } name
                ? await context.Async() is { } corrector && corrector.Name == name ? await Task.Run(() => corrector.Correct(sentence)) : null
                : await spelling.Accents.Async() is { } model ? await Task.Run(() => model.Restore(sentence)) : null;
        LogSentenceRead(language, sentence, corrected);
        return corrected;
    }

    /// <summary>What read a sentence of the language, by name, and whether it changed it, never the text: Android's spell checker, the context model or the accent model, the only ones Android's keyboard runs on a sentence.</summary>
    private void LogSentenceRead(StandardLanguage language, string sentence, string? corrected)
    {
        var applied = LanguageChoices.Applied(this, language.Code);
        var by = applied.System ? "Android's spell checker"
            : ContextModelOf(language.Code) is { } name ? $"the context model {name}"
            : applied.Accents ? "the accent model" : "nothing";
        Log.Detail($"Spelling: a sentence of {sentence.Length} characters in {language.Code} read by {by}: {(corrected is null ? "no answer" : corrected == sentence ? "unchanged" : "changed")}");
    }

    /// <summary>A message of the dictation's, said in the keyboard's toolbar, where the words offered show (the owner, 2026-11-14); floating on the screen only where the toolbar is not there.</summary>
    private void Notice(int text, bool lasting = false) => Notice(GetString(text), lasting);

    private void Notice(string text, bool lasting = false)
    {
        if (panel?.Say(text, lasting) != true)
        {
            Toast.MakeText(this, text, lasting ? ToastLength.Long : ToastLength.Short)!.Show();
        }
    }

    /// <summary>The last command said in the toolbar as understood, and how many the dictation going on had then: a new one, or the last heard otherwise, is said.</summary>
    private string understoodSaid = "";
    private int understoodCount;

    /// <summary>What was heard after the keyword said in the toolbar as it is understood (the owner, 2026-11-14): the command it was taken for, or the words no command is near to, so it is seen why one is not done.</summary>
    private void SayUnderstood(Spoken said)
    {
        if (said.Understood.Count == 0 || (said.Understood.Count == understoodCount && said.Understood[^1] == understoodSaid))
        {
            return;
        }

        understoodCount = said.Understood.Count;
        understoodSaid = said.Understood[^1];
        Notice(understoodSaid);
    }

    /// <summary>A sentence typed as Android's own spell checker corrects it, its misspellings as its first suggestion; none where it does not answer. With the detailed log on, how much it was asked about and how much it marked, never the text.</summary>
    private async Task<string?> CorrectedBySystem(StandardLanguage language, string sentence)
    {
        if (await (systemSpelling ??= new(this, Log.Write)).Check(sentence, language.Locale) is not { } marked)
        {
            return null;
        }

        var (text, changed) = SystemSpelling.Corrected(sentence, marked);
        Log.Detail($"Spelling: Android's spell checker asked about {sentence.Length} characters typed in {language.Code}: {marked.Count(place => place.Misspelled)} misspellings marked, {changed} with a word to write");
        return text;
    }

    /// <summary>The Spelling command is reading a text: a second one waits for it.</summary>
    private bool correcting;

    /// <summary>What the Spelling command last wrote, where, and what was there before, while it has not been taken back: Undo puts it back as it was.</summary>
    private (int At, string Written, string Before)? lastCorrection;

    /// <summary>
    /// The Spelling command's last correction taken back by Undo: the text as
    /// it was before it, written again in its place, while what it wrote is
    /// still there. The field's own undo does not know how: on the owner's
    /// headset it deleted the whole paragraph (2026-11-14). False where there
    /// is none to take back, or the text is no longer what it wrote.
    /// </summary>
    private bool TakeCorrectionBack()
    {
        if (lastCorrection is not { } last)
        {
            return false;
        }

        lastCorrection = null;
        if (CurrentInputConnection is not { } field || field.GetExtractedText(new Android.Views.InputMethods.ExtractedTextRequest(), 0) is not { Text: { } held } extracted)
        {
            return false;
        }

        var at = last.At - extracted.StartOffset;
        var text = held.ToString() ?? "";
        if (at < 0 || at + last.Written.Length > text.Length || text.Substring(at, last.Written.Length) != last.Written)
        {
            Log.Write("Voice typing: the text is no longer what Spelling wrote, so Undo is the field's own");
            return false;
        }

        field.SetSelection(last.At, last.At + last.Written.Length);
        field.CommitText(last.Before, 1);
        Log.Write("Voice typing: Spelling's correction taken back, the text as it was before it");
        return true;
    }

    /// <summary>Android's own spell checker, asked by the Spelling command where the language has it chosen, and by the Grammar command.</summary>
    private SystemSpelling? systemSpelling;

    /// <summary>The text a command reads: where the field's text starts, the part of it chosen, and that part as it was read.</summary>
    private sealed record Chosen(int Offset, int Start, int End, string Text);

    /// <summary>
    /// The text a command reads (Spelling, Grammar): what is selected, or all
    /// the text where nothing is, the dictation's words so far written for
    /// good first; none where the field's text cannot be read or is empty.
    /// </summary>
    private Chosen? ChosenForCommand(string command)
    {
        if (CurrentInputConnection is not { } field)
        {
            return null;
        }

        AfreshForCommand();
        if ((field.GetSelectedText(0)?.Length ?? 0) == 0)
        {
            Select(paragraph: false);
        }

        if (field.GetExtractedText(new Android.Views.InputMethods.ExtractedTextRequest(), 0) is not { Text: { } held } extracted)
        {
            Log.Warning($"Voice typing: the field's text could not be read, so {command} did nothing");
            return null;
        }

        var whole = held.ToString() ?? "";
        var start = Math.Clamp(Math.Min(extracted.SelectionStart, extracted.SelectionEnd), 0, whole.Length);
        var end = Math.Clamp(Math.Max(extracted.SelectionStart, extracted.SelectionEnd), 0, whole.Length);
        var text = whole[start..end];
        return text.Trim().Length == 0 ? null : new(extracted.StartOffset, start, end, text);
    }

    /// <summary>
    /// A command's text written in the place of what it read, found by where
    /// it was, only while that part of the field is still what was read: what
    /// was said or typed after it meanwhile stays. With what was there
    /// before kept, where Undo is to put it back (<see cref="TakeCorrectionBack"/>).
    /// False where the text changed meanwhile, which is left as it is.
    /// </summary>
    private bool WriteOverChosen(Chosen read, Java.Lang.ICharSequence written, bool undone)
    {
        if (CurrentInputConnection is { } now && now.GetExtractedText(new Android.Views.InputMethods.ExtractedTextRequest(), 0) is { Text: { } after } found
            && found.StartOffset == read.Offset && after.Length() >= read.End && (after.ToString() ?? "")[read.Start..read.End] == read.Text)
        {
            now.FinishComposingText();
            now.SetSelection(read.Offset + read.Start, read.Offset + read.End);
            now.CommitText(written, 1);
            lastCorrection = undone ? (read.Offset + read.Start, written.ToString() ?? "", read.Text) : null;
            selectedByCommand = false;
            return true;
        }

        Log.Write("Voice typing: the text changed while it was read, so it was left as it is");
        return false;
    }

    /// <summary>
    /// The Spelling command: what is selected, or all the text where nothing
    /// is, corrected by what the language's Spelling has chosen in the
    /// settings (the owner, 2026-11-14), whether or not Spelling is turned
    /// off from the toolbar: Android's own spell checker where it is chosen
    /// (its misspellings written as its first suggestion); else the
    /// language's context model alone where it is chosen, loaded for this
    /// where the keyboard has it not loaded; else its words as Correct words
    /// writes a misspelled one, then its accents by the accent model. It
    /// says in the keyboard's line that it is reading, a model taking many
    /// seconds for a long text, and how it ended.
    /// </summary>
    private async void CorrectSelected()
    {
        if (correcting)
        {
            Notice(Resource.String.voice_spelling_working);
            return;
        }

        if (ChosenForCommand("Spelling") is not { } read)
        {
            return;
        }

        var language = KeyPlusPreferences.Language(this);
        var bySystem = LanguageChoices.SystemSpellingIn(this, language.Code);
        var set = LanguageChoices.SpellingIn(this, language.Code).Alone();
        Log.Write($"Voice typing: Spelling in {language.Code} as its language has it chosen: Android's spell checker {(bySystem ? "on" : "off")}, context model {set.Context ?? "off"}, Correct words {(set.Words ? "on" : "off")}, accents {(set.Accents ? "on" : "off")}");
        if (!bySystem && set.Context is null && !set.Words && !set.Accents)
        {
            Notice(Resource.String.voice_spelling_nothing);
            return;
        }

        correcting = true;
        Notice(Resource.String.voice_spelling_working, lasting: true);
        ContextCorrector? own = null;
        try
        {
            string written;
            int changed;
            if (bySystem)
            {
                if (await (systemSpelling ??= new(this, Log.Write)).Check(read.Text, language.Locale) is not { } marked)
                {
                    Notice(Resource.String.voice_spelling_no_system);
                    return;
                }

                (written, changed) = SystemSpelling.Corrected(read.Text, marked);
                Log.Write($"Voice typing: Android's spell checker marked {marked.Count(place => place.Misspelled)} misspellings and {marked.Count(place => place.Grammar)} grammar errors in {read.Text.Length} characters; {changed} were corrected");
            }
            else
            {
                ContextCorrector? corrector = null;
                if (set.Context is { } name)
                {
                    // The keyboard's own where it is the one loaded; else, Spelling being off from the toolbar, loaded for this reading alone.
                    corrector = await context.Async() is { } loaded && loaded.Name == name
                        ? loaded
                        : own = await Task.Run(() => ContextCorrector.Load(System.IO.Path.Combine(KeyPlusPreferences.CorrectorsFolder(this), name)));
                    if (corrector is null)
                    {
                        Log.Write($"Voice typing: the context model chosen for {language.Code} is not there, so nothing was corrected");
                        Notice(Resource.String.voice_spelling_no_model);
                        return;
                    }
                }
                else if (set.Words && spelling.DictionaryFor(language) is { } dictionary && await dictionary.Async() is null)
                {
                    Log.Write($"Voice typing: {language.Code}'s dictionary is not downloaded, so its words are not corrected");
                }

                var accents = corrector is null && set.Accents ? await spelling.Accents.Async() : null;
                var parts = VoiceCommands.SentencesOf(read.Text);
                changed = 0;
                for (var at = 0; at < parts.Length; at += 2)
                {
                    var sentence = parts[at];
                    if (sentence.Trim().Length == 0)
                    {
                        continue;
                    }

                    string corrected;
                    if (corrector is not null)
                    {
                        corrected = await Task.Run(() => corrector.Correct(sentence));
                    }
                    else
                    {
                        var words = set.Words
                            ? VoiceCommands.WordsCorrected(sentence, word => spelling.FixAsChosen(language, word) is { Misspelled: true, Words: [var first, ..] } ? first : null)
                            : sentence;
                        corrected = accents is null ? words : await Task.Run(() => accents.Restore(words));
                    }

                    changed += corrected == sentence ? 0 : 1;
                    parts[at] = corrected;
                }

                written = string.Concat(parts);
                Log.Write($"Voice typing: Spelling read {(parts.Length + 1) / 2} sentences and changed {changed}");
            }

            if (changed == 0)
            {
                Notice(Resource.String.voice_spelling_none);
                return;
            }

            Notice(WriteOverChosen(read, new Java.Lang.String(written), undone: true) ? Resource.String.voice_spelling_done : Resource.String.voice_spelling_moved);
        }
        finally
        {
            own?.Dispose();
            correcting = false;
        }
    }

    /// <summary>
    /// The Grammar command: what is selected, or all the text where nothing
    /// is, asked of Android's own spell checker, and what it marks as a
    /// grammar error left marked in the field (the owner, 2026-11-14: "que lo
    /// deje marcado"), as Android marks them, with the words suggested for
    /// each, to be taken with a tap; nothing is rewritten. Said in the
    /// keyboard's line: how many were marked, or that none were.
    /// </summary>
    private async void MarkGrammar()
    {
        if (correcting)
        {
            Notice(Resource.String.voice_spelling_working);
            return;
        }

        if (ChosenForCommand("Grammar") is not { } read)
        {
            return;
        }

        var language = KeyPlusPreferences.Language(this);
        correcting = true;
        Notice(Resource.String.voice_spelling_working, lasting: true);
        try
        {
            if (await (systemSpelling ??= new(this, Log.Write)).Check(read.Text, language.Locale) is not { } marked)
            {
                Notice(Resource.String.voice_spelling_no_system);
                return;
            }

            var grammar = marked.Where(place => place.Grammar && place.At + place.Length <= read.Text.Length).ToList();
            Log.Write($"Voice typing: Android's spell checker marked {marked.Count(place => place.Misspelled)} misspellings and {grammar.Count} grammar errors in {read.Text.Length} characters of {language.Code}");
            if (grammar.Count == 0)
            {
                Notice(Resource.String.voice_grammar_none);
                return;
            }

            var text = new Android.Text.SpannableString(read.Text);
            var locale = Java.Util.Locale.ForLanguageTag(language.Locale);
            foreach (var place in grammar)
            {
                text.SetSpan(
                    new Android.Text.Style.SuggestionSpan(this, locale, [.. place.Suggestions], Android.Text.Style.SuggestionSpanFlags.GrammarError, null),
                    place.At,
                    place.At + place.Length,
                    Android.Text.SpanTypes.ExclusiveExclusive);
            }

            Notice(WriteOverChosen(read, text, undone: false) ? GetString(Resource.String.voice_grammar_marked, grammar.Count) : GetString(Resource.String.voice_spelling_moved));
        }
        finally
        {
            correcting = false;
        }
    }

    /// <summary>A command's move of the caret to the text's end or its start, nothing left selected.</summary>
    private void GoTo(bool end)
    {
        if (CurrentInputConnection is not { } field)
        {
            return;
        }

        AfreshForCommand();
        if (field.GetExtractedText(new Android.Views.InputMethods.ExtractedTextRequest(), 0) is not { Text: { } held } extracted)
        {
            Log.Warning("Voice typing: the field's text could not be read, so the caret was not moved");
            return;
        }

        var at = extracted.StartOffset + (end ? held.Length() : 0);
        field.SetSelection(at, at);
        selectedByCommand = false;
    }

    /// <summary>
    /// A command's selection: all the field's text, or the paragraph the
    /// caret is in, between its new lines; words said then take the
    /// selection's place, as typed ones do.
    /// </summary>
    private void Select(bool paragraph)
    {
        if (CurrentInputConnection is not { } field)
        {
            return;
        }

        AfreshForCommand();
        if (field.GetExtractedText(new Android.Views.InputMethods.ExtractedTextRequest(), 0) is not { Text: { } held } extracted)
        {
            Log.Warning("Voice typing: the field's text could not be read, so nothing was selected");
            return;
        }

        var text = held.ToString() ?? "";
        var start = 0;
        var end = text.Length;
        if (paragraph)
        {
            var caret = Math.Clamp(extracted.SelectionStart, 0, text.Length);

            // On an empty line (after a new paragraph, the text's end), the paragraph before it: an empty one selects nothing.
            while (caret > 0 && (caret == text.Length || text[caret] == '\n') && char.IsWhiteSpace(text[caret - 1]))
            {
                caret--;
            }

            start = caret == 0 ? 0 : text.LastIndexOf('\n', caret - 1) + 1;
            end = text.IndexOf('\n', caret) is >= 0 and var line ? line : text.Length;
        }

        var taken = field.SetSelection(extracted.StartOffset + start, extracted.StartOffset + end);
        selectedByCommand = end > start;

        // Only numbers, never the text: where the caret was and what was asked to be selected, to tell why nothing shows as selected.
        Log.Write($"Voice typing: {(paragraph ? "the paragraph" : "all")} selected: the field holds {text.Length} characters from {extracted.StartOffset}, the caret was at {extracted.SelectionStart} to {extracted.SelectionEnd}, asked {start} to {end}, the field {(taken ? "took it" : "refused it")} and now has {field.GetSelectedText(0)?.Length ?? 0} selected");
    }

    /// <summary>The field's last word before the caret deleted, or its last sentence, back to the end of the one before it: a command's, where the dictation has no words of its own to delete.</summary>
    private void DeleteBefore(bool sentence)
    {
        if (CurrentInputConnection is not { } field || field.GetTextBeforeCursor(DeleteReach, 0)?.ToString() is not { Length: > 0 } before)
        {
            return;
        }

        var kept = before.TrimEnd();
        if (sentence)
        {
            kept = kept.TrimEnd('.', '?', '!');
            kept = kept[..(kept.LastIndexOfAny(['.', '?', '!', '\n']) + 1)];
        }
        else
        {
            kept = kept[..(kept.LastIndexOfAny([' ', '\n']) + 1)];
        }

        field.DeleteSurroundingText(before.Length - kept.Length, 0);
    }

    /// <summary>The dictation stopped: all its words written for good in its composing text's place.</summary>
    private async void EndDictation()
    {
        if (dictation is not { Recording: true } going || transcribing)
        {
            return;
        }

        transcribing = true;
        sentWhileStopping = false;
        panel?.ShowListening(false, 0);
        try
        {
            var heard = await going.Stop();
            var text = VoiceCommands.Apply(heard, spokenLocale, open: false, spokenCase).Text;
            ForgetCommands();
            if (sentWhileStopping)
            {
                Log.Write("Voice typing: stopped; its words were sent as it stopped, so they are not written again");
            }
            else if (text.Length > 0)
            {
                CurrentInputConnection?.CommitText(WithLead(text), 1);
                Log.Write($"Voice typing: stopped, {text.Length} characters written");
            }
            else if (heard.Length > 0)
            {
                // Only commands were said: nothing of them stays written.
                CurrentInputConnection?.CommitText("", 1);
            }
            else
            {
                CurrentInputConnection?.FinishComposingText();
                Notice(Resource.String.voice_nothing_heard);
            }
        }
        catch (VoiceTyping.SignInRefused)
        {
            Log.Write("ia-voice's proxy did not take the user and password.");
            CurrentInputConnection?.FinishComposingText();
            Notice(Resource.String.voice_sign_in_refused);
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Log.Warning($"ia-voice did not answer", failure);
            CurrentInputConnection?.FinishComposingText();
            Notice(Resource.String.voice_unavailable);
        }
        finally
        {
            transcribing = false;
        }
    }

    /// <summary>
    /// Enter, or the field started again (a chat's send button empties it and
    /// restarts it), while dictating: the words so far written for good and
    /// forgotten, the microphone left listening, so the field does not get
    /// them written again with the next ones heard. While a dictation is
    /// stopping, its last words are not written either: they went as they were.
    /// </summary>
    private void ForgetSpoken(string why)
    {
        if (transcribing)
        {
            if (!sentWhileStopping)
            {
                sentWhileStopping = true;
                CurrentInputConnection?.FinishComposingText();
                Log.Write($"Voice typing: {why} while it was stopping");
            }

            return;
        }

        if (dictation is not { Recording: true } going)
        {
            return;
        }

        CurrentInputConnection?.FinishComposingText();
        var keepUnread = VoicePreferences.KeepAfterSend(this);
        going.Forget(keepUnread);
        ForgetCommands();
        spokenCase = spokenCaseNow;
        spokenLead = null;
        Log.Write($"Voice typing: {why} while listening, so it starts afresh, still listening; what was said and not written yet {(keepUnread ? "is still written" : "is dropped")}");
    }

    /// <summary>The field let the keyboard go while dictating: the dictation dropped, the words so far left as written.</summary>
    private void DropDictation()
    {
        if (dictation is not { Recording: true } going)
        {
            return;
        }

        going.Dispose();
        dictation = null;
        ForgetCommands();
        CurrentInputConnection?.FinishComposingText();
        panel?.ShowListening(false, 0);
    }

    /// <summary>
    /// Something copied, in any app, kept in the copied list: an image, read
    /// into a file of its own while Android lets the keyboard read it, or a
    /// text. The keyboard in use is the one app Android lets read the
    /// clipboard whenever it changes.
    /// </summary>
    private void OnCopied(object? sender, EventArgs e)
    {
        if (clipboard is null || clipboardManager?.PrimaryClip is not { ItemCount: > 0 } clip)
        {
            return;
        }

        var item = clip.GetItemAt(0)!;
        var mimeType = item.Uri is { } uri ? ContentResolver?.GetType(uri) : null;
        if (mimeType?.StartsWith("image/", StringComparison.Ordinal) == true)
        {
            try
            {
                using var image = ContentResolver!.OpenInputStream(item.Uri!)!;
                clipboard.AddImage(image, mimeType);
            }
            catch (Exception unreadable) when (unreadable is Java.Lang.SecurityException or Java.IO.IOException or IOException)
            {
                Log.Warning($"The image copied could not be read", unreadable);
            }

            return;
        }

        clipboard.Add(item.CoerceToText(this)?.ToString());
    }

    /// <summary>
    /// An image copied pasted into the field, as Android hands a keyboard's
    /// content to an app (commitContent), with the right to read it; an app
    /// whose field takes no images is told so, and nothing is pasted.
    /// </summary>
    private void PasteImage(ClipboardHistory.Entry image)
    {
        var accepted = CurrentInputEditorInfo?.ContentMimeTypes ?? [];
        if (!accepted.Any(type => ClipDescription.CompareMimeTypes(image.MimeType, type)))
        {
            Android.Widget.Toast.MakeText(this, "This field takes no images", Android.Widget.ToastLength.Short)!.Show();
            return;
        }

        var content = new InputContentInfo(ClipboardImages.UriOf(image.Image!), new ClipDescription("Image", [image.MimeType!]));
        CurrentInputConnection?.CommitContent(content, InputContentFlags.GrantReadUriPermission, null);
    }

    /// <summary>
    /// Edit: the editor may write too, so one that saves over it changes the image in the clipboard itself; one that
    /// saves a copy (Google Photos, Samsung's), the copy is taken in its place as the keyboard shows again (<see cref="TakeEdited"/>).
    /// </summary>
    private void EditImage(ClipboardHistory.Entry image)
    {
        editing = (image, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        OpenImage(image, Intent.ActionEdit, ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission, "edits", Resource.String.no_image_editor);
    }

    /// <summary>The image sent to the editor and when, in seconds as the photos' DATE_ADDED counts them; none, nothing being edited.</summary>
    private (ClipboardHistory.Entry Image, long Since)? editing;

    /// <summary>How long after Edit a photo saved is taken as the editor's copy.</summary>
    private static readonly TimeSpan EditingTime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The keyboard shown again after Edit: the newest photo saved since, not a screenshot, is the editor's copy, and
    /// is written into the clipboard's image (<see cref="ClipboardHistory.ReplaceImage"/>); the photo stays where the
    /// editor saved it. None yet (the keyboard opened inside the editor), it is looked for again, for <see cref="EditingTime"/>.
    /// Only with the right to read the photos, as the screenshots.
    /// </summary>
    private void TakeEdited()
    {
        if (editing is not { } now || !ScreenshotWatcher.Allowed(this))
        {
            return;
        }

        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - now.Since > EditingTime.TotalSeconds)
        {
            editing = null;
            return;
        }

        var photos = Android.Provider.MediaStore.Images.Media.ExternalContentUri!;
        using var found = ContentResolver!.Query(
            photos,
            [Android.Provider.IBaseColumns.Id, Android.Provider.MediaStore.IMediaColumns.MimeType],
            $"{Android.Provider.MediaStore.IMediaColumns.DateAdded} >= ? AND {Android.Provider.MediaStore.IMediaColumns.RelativePath} NOT LIKE ?",
            [$"{now.Since}", "%Screenshots%"],
            $"{Android.Provider.MediaStore.IMediaColumns.DateAdded} DESC");
        if (found is null || !found.MoveToFirst())
        {
            return;
        }

        var id = found.GetLong(0);
        try
        {
            using var copy = ContentResolver.OpenInputStream(ContentUris.WithAppendedId(photos, id))!;
            clipboard!.ReplaceImage(now.Image, copy, found.GetString(1) ?? now.Image.MimeType ?? "image/png");
            editing = null;
            Log.Write($"Clipboard: the image edited taken from the photo the editor saved ({id})");
        }
        catch (Exception unreadable) when (unreadable is Java.Lang.SecurityException or Java.IO.IOException or IOException)
        {
            // Still being written: read again the next time the keyboard shows.
            Log.Warning($"Clipboard: the photo the editor saved ({id}) could not be read yet", unreadable);
        }
    }

    private void ViewImage(ClipboardHistory.Entry image) =>
        OpenImage(image, Intent.ActionView, ActivityFlags.GrantReadUriPermission, "shows", Resource.String.no_image_viewer);

    /// <summary>
    /// An image copied opened in the phone's own app for it (its viewer,
    /// ACTION_VIEW, or its editor, ACTION_EDIT), with the rights granted, as
    /// a new task over the app typed in; with none on the phone, told so.
    /// </summary>
    private void OpenImage(ClipboardHistory.Entry image, string action, ActivityFlags granted, string does, int none)
    {
        var open = new Intent(action);
        open.SetDataAndType(ClipboardImages.UriOf(image.Image!), image.MimeType);
        open.AddFlags(ActivityFlags.NewTask | granted);
        try
        {
            StartActivity(open);
        }
        catch (ActivityNotFoundException)
        {
            Log.Write($"Clipboard: no app on the phone {does} images");
            Android.Widget.Toast.MakeText(this, GetString(none), Android.Widget.ToastLength.Short)!.Show();
        }
    }

    /// <summary>
    /// The panel, with the layout of the screen the keyboard is on. Made again
    /// at each configuration change (the phone turned, a Fold opened), so
    /// each screen opens as it was left.
    /// </summary>
    public override View? OnCreateInputView()
    {
        panel?.Release();
        shownColors = StandardColors.Chosen(this, StandardColors.App);
        var screen = KeyPlusPreferences.ScreenOf(this, Display?.DisplayId ?? Android.Views.Display.DefaultDisplay);
        var preferences = KeyPlusPreferences.ForScreen(this, screen);
        Watch(preferences);
        placed = new PanelPlacement(preferences);
        if (!CanFloat)
        {
            placed.Floating = false;
        }

        // It opens on its letters the first time, as a keyboard does, on a phone and on a headset;
        // on a phone, on the standard keyboard, Gboard's.
        panel = new KeyPanel(this, preferences, clipboard!, SendKey, TypeText, lettersFirst: true, keyboardScreen: OnHeadset ? null : screen, floating: placed.Floating)
        {
            Enter = PerformEnter,
            Dockable = false,
            PasteImage = PasteImage,
            EditImage = EditImage,
            ViewImage = ViewImage,
            Settings = [new(GetString(Resource.String.switch_keyboard)!, ShowKeyboardPicker)],
        };
        placed.Mode = panel.Mode;
        placed.Pc = panel.Keyboard?.Base == Keyboards.StandardPcBase;

        // Made again in the same field (Standard and Standard PC swapped, its colours changed): suited to it still.
        panel.FieldIs(fieldKind);
        panel.InDocument = documentField;
        placed.Landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
        panel.Scale = placed.Scale;
        if (OnHeadset)
        {
            panel.Resizing += OnResizing;
            // The keys sized to the headset's box, whatever its mode.
            panel.SideKeys = false;
            panel.Root.LayoutChange += (_, _) => FillBox();
        }
        else
        {
            // Moved and sized from ⚙, or a corner's grip dragged, a large one.
            // What was copied in the title bar, as Gboard has it.
            panel.Settings = PhoneSettings();
            panel.GridTiles = GridTiles();
            panel.CopiedInTitleBar = true;

            // Words swiped over the letters, as Gboard's (FUTO Swipe).
            panel.Swiping = SwipeOn();
            panel.GlidesFor = language => LanguageChoices.Glides(this, language);
            panel.Fixing = (language, word) => WordsField ? spelling.Fix(language, word) : null;
            panel.SpellingIn = language => LanguageChoices.Applied(this, language.Code);
            // A language's context model reads its sentences where it is on, the accent model where its accents are:
            // never both, its settings let only one. A corrector loaded for another language is not used for this one.
            panel.CorrectSentence = CorrectedSentence;
            // Android's own spell checker answers a moment later, never at once: Enter does not wait for it.
            panel.CorrectSentenceNow = (language, sentence) =>
            {
                using var step = Stall.Doing($"Enter: the sentence written again by its model, {sentence.Length} characters");
                var corrected = LanguageChoices.Applied(this, language.Code).System ? null
                    : ContextModelOf(language.Code) is { } name
                        ? context.InUse() is { } corrector && corrector.Name == name ? corrector.Correct(sentence) : null
                        : spelling.Accents.InUse()?.Restore(sentence);
                LogSentenceRead(language, sentence, corrected);
                return corrected;
            };
            panel.TextAfterCaret = () => CurrentInputConnection?.GetTextAfterCursor(1, 0)?.ToString();
            panel.SelectionCase = TurnSelectionCase;

            // Nothing learnt by itself, nor while Autocorrect or Spelling is off (writing code): a word no list has offered to learn with a tap.
            panel.Learnable = (language, word) => WordsField && personal.LearnTyped && Learns(language) && spelling.Unknown(language, word);
            panel.OnlyInHunspell = (language, word) => WordsField && spelling.OnlyInHunspell(language, word);
            panel.Sure = (language, word, offered) => WordsField ? spelling.Sure(language, word, offered) : null;
            panel.SaidWithoutModel = (language, word) => ContextCorrector.Said(null, null, word, [], LanguageChoices.BoldPercentIn(this, language.Code), LanguageChoices.ModelBeams(this));
            // A misspelling's word first; else the one the model gave the language's Percentage for bold.
            panel.SureOfModel = (language, word, offered) => WordsField
                ? spelling.SureOfModel(language, word, offered) ?? WordSuggestions.ByPercent(lastScored, offered, LanguageChoices.BoldPercentIn(this, language.Code))
                : null;
            panel.Learn = (language, word) =>
            {
                personal.Learn(language.Code, word);
                Log.Write($"Dictionary: a word learnt in {language.Code}, from the toolbar");
                swipeTyping?.Forget();
            };
            panel.LanguageChanged += language =>
            {
                PrepareLanguage(language);
                panel!.GridTiles = GridTiles();
            };
            panel.VoiceTapped += Dictate;
            panel.Suggesting = (language, typed) =>
            {
                using var step = Stall.Doing($"the words offered for a word of {typed.Length} letters");
                return accountField ? [.. Addresses(typed).Take(WordSuggestions.Offered)]
                    : WordsField ? personal.WithAddresses(spelling.Suggest(language, typed), typed, WordSuggestions.Offered) : [];
            };
            // While a word is typed, the words the language's context model offers for its sentence (llm-create taught
            // them), never mixed with the word list's nor filtered by it (WordSuggestions.OfModel); none where it has no
            // model on, or the field is not words'.
            panel.ModelWindowOn = () => LanguageChoices.ModelWindow(this);
            panel.ModelSuggesting = async (language, sentence, cancel) =>
            {
                if (!WordsField || ContextModelOf(language.Code) is not { } named)
                {
                    return [];
                }

                // Said in the debug window, where it is on: the model chosen, the one really loaded, what it gave.
                var beams = LanguageChoices.ModelBeams(this);
                if (await context.Async() is not { } suggester || suggester.Name != named)
                {
                    panel?.ShowModelWindow(ContextCorrector.Said(named, null, sentence, [], LanguageChoices.BoldPercentIn(this, language.Code), beams));
                    return [];
                }

                var scored = await Task.Run(() => suggester.SuggestScored(sentence, language.Code, cancel, beams), cancel);
                lastScored = scored;
                panel?.ShowModelWindow(ContextCorrector.Said(named, suggester.Name, sentence, scored, LanguageChoices.BoldPercentIn(this, language.Code), beams));
                return WordSuggestions.OfModel(sentence[(sentence.LastIndexOf(' ') + 1)..], [.. scored.Select(offered => offered.Word)]);
            };
            panel.KnownWord = (language, word) => !spelling.Unknown(language, word);
            panel.IsWord = spelling.IsWord;
            panel.Meaning = (language, word) => WordsField ? spelling.Meant(language, word) : [];
            panel.ModelOffers = language => WordsField && ContextModelOf(language.Code) is not null && LanguageChoices.ContextSuggestsIn(this, language.Code);
            panel.OrderSwiped = (language, read) => personal.Ordered(language.Code, read);
            panel.SwipeChosen = (language, read, word) =>
            {
                if (Learns(language))
                {
                    personal.Chose(language.Code, read, word);
                }
            };
            panel.WordBeforeCaret = () =>
            {
                // An account's field: the address being typed whole, up to the last space.
                using var step = Stall.Doing("the field asked for the word before the caret");
                var before = CurrentInputConnection?.GetTextBeforeCursor(accountField ? AddressReach : WordReach, 0)?.ToString() ?? "";
                var start = before.Length;
                while (start > 0 && (accountField ? !char.IsWhiteSpace(before[start - 1]) : char.IsLetter(before[start - 1])))
                {
                    start--;
                }

                return before[start..];
            };
            panel.TextBeforeCaret = () => CurrentInputConnection?.GetTextBeforeCursorFormatted(1, 0)?.ToString();
            panel.RecentText = () =>
            {
                using var step = Stall.Doing("the field asked for the sentence before the caret");
                return CurrentInputConnection?.GetTextBeforeCursor(SentenceReach, 0)?.ToString();
            };
            panel.ReplaceBeforeCaret = (length, text) =>
            {
                if (CurrentInputConnection is not { } field)
                {
                    return;
                }

                // Who wrote the text again, by the keyboard's method that asked, and what marks it put, never the text.
                if (Log.Detailed)
                {
                    var asker = new System.Diagnostics.StackTrace(1).GetFrames()
                        .Select(frame => frame.GetMethod())
                        .FirstOrDefault(method => method?.DeclaringType == typeof(KeyPanel) && method.Name != "Replace")?.Name ?? "unknown";
                    var marks = string.Concat(text.Where(character => character is '¿' or '¡' or '?' or '!' or '.' or ','));
                    Log.Detail($"Field: {length} characters before the caret written again as {text.Length} by KeyPanel.{asker}{(marks.Length > 0 ? $", its marks {marks}" : "")}");
                }

                field.BeginBatchEdit();
                field.DeleteSurroundingText(length, 0);
                field.CommitText(text, 1);
                field.EndBatchEdit();
            };
            // A long press, on the bar's buttons, its free room or between the
            // keys, moves the keyboard (docked, up and down); a corner's grip
            // dragged, or a long press near a corner, sizes it from there, as
            // Redimensionar does.
            panel.Moving += (drag, dx, dy) => Adjust(KeyboardFrame.Part.Whole, drag, dx, dy);
            panel.Resizing += (corner, drag, dx, dy) => Adjust(
                ((corner & KeyPanel.Corner.Top) != 0 ? KeyboardFrame.Part.Top : KeyboardFrame.Part.Bottom)
                | ((corner & KeyPanel.Corner.Left) != 0 ? KeyboardFrame.Part.Left : KeyboardFrame.Part.Right),
                drag,
                dx,
                dy);
            frame = new KeyboardFrame(this);
            panel.ResizeRequested += () => ShowFrame(resizing: true);
            panel.HideRequested += () =>
            {
                hideAsked = true;
                RequestHideSelf(0);
            };
            panel.ResetSizeRequested += ResetSize;
            frame.Dragged += Adjust;
            frame.ResetRequested += ResetSize;
            frame.CancelRequested += CancelFrame;
            frame.DoneRequested += frame.Hide;
            box = new FrameLayout(this);
            box.AddView(panel.Root, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            box.AddView(frame, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0));

            // The frame as tall as the keys, not as the room it would stretch the box to.
            panel.Root.LayoutChange += (_, change) =>
            {
                var height = change.Bottom - change.Top;
                if (frame.LayoutParameters!.Height != height)
                {
                    frame.LayoutParameters.Height = height;
                    frame.Post(frame.RequestLayout);
                }
            };
            container = new FrameLayout(this);
            ground = new View(this);
            ground.SetBackgroundColor(panel.GroundColor);
            container.AddView(ground);
            container.AddView(box);
            if (KeyPlusPreferences.IsHeadset(this))
            {
                AsHeadsetCard(box, ground);
            }

            // Editar's card above the keys, over the app, as Gboard's.
            panel.EditorOutside = true;
            container.AddView(panel.EditorCard);
            panel.EditingChanged += () => container.Post(Place);

            // The keys' height changes with their size and mode: in a window
            // kept inside the room, and the editor's card kept above them.
            box.LayoutChange += (_, _) => box.Post(Place);
            Place();
        }

        panel.UsualSizeRequested += OnUsualSizeRequested;
        panel.ModeChanged += OnModeChanged;
        return container ?? panel.Root;
    }

    /// <summary>⚙ on a phone, as Gboard's tiles: Mover, Redimensionar, the two modes, the one in use marked (where it may float), and the keyboard picker.</summary>
    private IReadOnlyList<KeyPanel.Setting> PhoneSettings()
    {
        var windowed = placed?.Floating == true;
        KeyPanel.Setting[] modes = CanFloat
            ?
            [
                new(GetString(Resource.String.mode_normal)!, () => SetWindowed(false), "⬓", InUse: !windowed),
                new(GetString(Resource.String.mode_window)!, () => SetWindowed(true), "❐", InUse: windowed),
            ]
            : [];
        return
        [
            new(GetString(Resource.String.move)!, () => ShowFrame(resizing: false), "✥"),
            new(GetString(Resource.String.resize)!, () => ShowFrame(resizing: true), "⇲"),
            new(GetString(Resource.String.design)!, () => panel?.Design(), "✎"),
            .. modes,
            new(GetString(Resource.String.switch_keyboard)!, ShowKeyboardPicker, "🌐"),
        ];
    }

    /// <summary>
    /// Whether the keyboard may float: not as the phone's keyboard on a headset, whose window the headset places in a box
    /// of its own, so floating only moved it inside that box, smaller or cut; there it is docked, filling the box.
    /// </summary>
    private bool CanFloat => !KeyPlusPreferences.IsHeadset(this) || OnHeadset;

    /// <summary>
    /// The standard keyboard's grid (⊞), Gboard's buttons in Gboard's order
    /// as the owner's Fold has them, then the keyboard's own: Flotante is
    /// Modo ventana, Deshacer Ctrl+Z; the rest not made yet say so.
    /// </summary>
    private IReadOnlyList<GridTile> GridTiles()
    {
        void NotMade(int name) => panel?.NotMadeYet(GetString(name));

        // The owner's sign, a screen with keys; crossed while the keyboard floats, as Gboard's; a tap, the other state.
        GridTile[] floating = !CanFloat ? []
            : placed?.Floating == true
                ? [new("floating", GetString(Resource.String.floating), Resource.Drawable.ic_grid_floating_off, () => SetWindowed(false))]
                : [new("floating", GetString(Resource.String.floating), Resource.Drawable.ic_grid_floating, () => SetWindowed(true))];
        return
        [
            .. floating,
            new("share", GetString(Resource.String.share), Resource.Drawable.ic_grid_share, () => NotMade(Resource.String.share)),
            new("emojis", "Emojis", Resource.Drawable.ic_key_emoji, () => panel?.ShowEmojis(), More: true),
            new("undo", GetString(Resource.String.undo), Resource.Drawable.ic_grid_undo, () => SendKey(Keycode.Z, MetaKeyStates.CtrlOn | MetaKeyStates.CtrlLeftOn)),
            new("move", GetString(Resource.String.move), Resource.Drawable.ic_grid_move, () => ShowFrame(resizing: false)),
            new("switchKeyboard", GetString(Resource.String.switch_keyboard), Resource.Drawable.ic_grid_keyboard, ShowKeyboardPicker),
            new("spelling", GetString(Resource.String.spelling), Resource.Drawable.ic_tool_spellcheck, SpellingTapped,
                On: LanguageChoices.SpellingOn(this) && LanguageChoices.CanCorrect(this, KeyPlusPreferences.Language(this).Code)),
            new("glide", GetString(Resource.String.glide), Resource.Drawable.ic_settings_gesture, GlideTapped,
                On: LanguageChoices.Glides(this, KeyPlusPreferences.Language(this))),
            new("debug", GetString(Resource.String.context_model_window), Resource.Drawable.ic_tool_debug, DebugTapped, On: LanguageChoices.ModelWindow(this)),
        ];
    }

    /// <summary>Whether the dictionary learns from what is typed in a language: only while its Autocorrect is on and Spelling is not off.</summary>
    private bool Learns(StandardLanguage language) => LanguageChoices.Applied(this, language.Code).Autocorrect;

    /// <summary>
    /// The Spelling tool, as Windows' button: Spelling on and off at once
    /// (off to write code); the language typed in without a dictionary, said
    /// in the toolbar with Download beside it, which fetches its Correct
    /// words' files and turns them on. Nothing is fetched but by that tap.
    /// </summary>
    private void SpellingTapped()
    {
        var language = KeyPlusPreferences.Language(this);
        if (!LanguageChoices.CanCorrect(this, language.Code))
        {
            Log.Write($"Spelling: nothing downloaded to correct {language.Code} with, so the tool stays off");
            if (SpellingDictionary.Has(language.Code))
            {
                var fetched = LanguageOptions.DictionaryOf(language);
                OfferDownload(GetString(Resource.String.spelling_no_dictionary, new Java.Lang.String(language.Name)), fetched, () =>
                {
                    LanguageChoices.SetSpelling(this, language.Code, LanguageChoices.SpellingIn(this, language.Code) with { Words = true });
                    LanguageChoices.SetSpellingOn(this, true);
                });
            }

            return;
        }

        LanguageChoices.SetSpellingOn(this, !LanguageChoices.SpellingOn(this));
        panel!.GridTiles = GridTiles();
        SentenceShift();
    }

    /// <summary>The Debug tool: the small window with what the context model really gave on or off, shown at the next letter.</summary>
    private void DebugTapped()
    {
        var on = !LanguageChoices.ModelWindow(this);
        LanguageChoices.SetModelWindow(this, on);
        if (!on)
        {
            panel?.HideModelWindow();
        }

        panel!.GridTiles = GridTiles();
    }

    /// <summary>The Glide typing tool: Glide typing on or off for every language; without the model or the language typed in's word list, said in the toolbar with Download beside it, for what is missing.</summary>
    private void GlideTapped()
    {
        var language = KeyPlusPreferences.Language(this);
        if (!SwipeData.ReadyFor(language))
        {
            Log.Write($"Glide typing: {language.Code}'s word list or the model is not downloaded, so the tool stays off");
            OfferDownload(GetString(Resource.String.glide_not_downloaded, new Java.Lang.String(language.Name)), LanguageOptions.GlideOf(language),
                () => LanguageChoices.SetGlideOn(this, true));
            return;
        }

        LanguageChoices.SetGlideOn(this, !LanguageChoices.GlideOn(this));
        panel!.GridTiles = GridTiles();
        PrepareLanguage(language);
    }

    /// <summary>What a tool lacks, offered in the toolbar with Download (<see cref="KeyPanel.OfferDownload"/>); once fetched, what it is for turned on and the tools lit again.</summary>
    private void OfferDownload(string missing, Fetched fetched, Action turnOn) =>
        panel?.OfferDownload(missing, failure => GetString(fetched.Failed, new Java.Lang.String(failure.Message)),
            progress => fetched.Download(progress, CancellationToken.None), () =>
            {
                turnOn();
                PrepareLanguage(KeyPlusPreferences.Language(this));
                panel!.GridTiles = GridTiles();
            });

    /// <summary>Android's keyboard picker, to change for another keyboard.</summary>
    private void ShowKeyboardPicker() => ((InputMethodManager)GetSystemService(InputMethodService)!).ShowInputMethodPicker();

    /// <summary>
    /// A drag of the whole keyboard ended, docking and undocking by dragging
    /// being on: floating, its bottom within <see cref="DockReachDp"/> of the
    /// room's, it docks; docked, raised more than half its height, it floats
    /// where it was let go, its lift as before the drag.
    /// </summary>
    private void DockOrFloat(int lift, int liftBefore)
    {
        if (placed is null || box is null)
        {
            return;
        }

        var room = Room();
        if (placed.Floating)
        {
            if (placed.Y + box.Height >= room.Height - Dp(DockReachDp))
            {
                SetWindowed(false);
            }

            return;
        }

        if (lift - liftBefore > box.Height / 2)
        {
            // The docked layout's lift as before the drag; then, floating, which keeps its own, where it was let go.
            placed.Lift = liftBefore;
            placed.Floating = true;
            (placed.Width, placed.X) = (box.Width, box.Left);
            placed.Y = room.Height - room.Below - lift - box.Height;
            SetWindowed(true);
        }
    }

    /// <summary>
    /// The caret moved, or the field: a keyboard in a window that covers the
    /// text (<see cref="Avoided"/>: the field, or the caret's line in a tall
    /// one), keeping clear of it being on, moves above it where there is room,
    /// else below it, <see cref="CaretGapDp"/> away, else to the side with more
    /// room. Where it stood is kept, as after a drag: it stays clear of the
    /// text from then on. Each choice is written to the log.
    /// </summary>
    public override void OnUpdateCursorAnchorInfo(CursorAnchorInfo? cursorAnchorInfo)
    {
        base.OnUpdateCursorAnchorInfo(cursorAnchorInfo);
        var skipped = cursorAnchorInfo is null ? "no caret told"
            : placed is not { Floating: true } ? "docked"
            : box is null || container is null || box.Height == 0 ? "not laid out"
            : OnHeadset ? "on a headset"
            : !KeyPlusPreferences.Global(this).GetBoolean(KeyPlusPreferences.AvoidCaretKey, true) ? "turned off"
            : float.IsNaN(cursorAnchorInfo.InsertionMarkerTop) && cursorAnchorInfo.EditorBoundsInfo?.EditorBounds is null ? "the app tells neither its caret nor its field"
            : null;
        if (skipped is not null || cursorAnchorInfo is null || placed is null || box is null || container is null)
        {
            if (skipped != caretSkipLogged)
            {
                caretSkipLogged = skipped;
                Log.Detail($"Caret: not avoided, {skipped}");
            }

            return;
        }

        caretSkipLogged = null;

        // The caret and the field, from the field's own place to the screen's.
        var matrix = cursorAnchorInfo.Matrix;
        float[] caret = [cursorAnchorInfo.InsertionMarkerHorizontal, cursorAnchorInfo.InsertionMarkerTop, cursorAnchorInfo.InsertionMarkerHorizontal, cursorAnchorInfo.InsertionMarkerBottom];
        matrix?.MapPoints(caret);
        Android.Graphics.RectF? field = null;
        if (cursorAnchorInfo.EditorBoundsInfo?.EditorBounds is { } bounds)
        {
            field = new Android.Graphics.RectF(bounds);
            matrix?.MapRect(field);
        }

        // All on the room's terms, from the keyboard's window's top.
        var origin = new int[2];
        container!.GetLocationOnScreen(origin);
        var at = new int[2];
        box.GetLocationOnScreen(at);
        var room = Room();
        var gap = Dp(CaretGapDp);
        var avoided = Avoided(field, caret, origin, gap, room.Height);
        var top = at[1] - origin[1];
        var covered = avoided.Bottom > top && avoided.Top < top + box.Height && avoided.Right > at[0] && avoided.Left < at[0] + box.Width;
        if (!covered)
        {
            if (caretSkipLogged != "clear")
            {
                caretSkipLogged = "clear";
                Log.Detail($"Text at {avoided.ToShortString()}, clear of the keyboard at {at[0]},{at[1]} ({box.Width}x{box.Height}), window from {origin[1]}");
            }

            return;
        }

        caretSkipLogged = null;
        Log.Detail($"Text at {avoided.ToShortString()} under the keyboard at {at[0]},{at[1]} ({box.Width}x{box.Height}): moved");
        var above = (int)avoided.Top - gap - box.Height;
        var below = (int)avoided.Bottom + gap;
        placed.Y = above >= 0 ? above
            : below + box.Height <= room.Height ? below
            : avoided.Top >= room.Height - avoided.Bottom ? 0 : room.Height - box.Height;
        placed.Save();
        Place();
    }

    /// <summary>
    /// What the keyboard keeps clear of, on the room's terms: the whole field
    /// where the keyboard fits above or below it, so a field it covers in part
    /// is cleared too; else, a field too tall for that (an editor), the line
    /// the caret is on, across the field; with no field told, the caret alone.
    /// </summary>
    private Android.Graphics.RectF Avoided(Android.Graphics.RectF? field, float[] caret, int[] origin, int gap, int roomHeight)
    {
        var hasCaret = !float.IsNaN(caret[1]);
        if (field is { } whole)
        {
            var shifted = new Android.Graphics.RectF(whole.Left - origin[0], whole.Top - origin[1], whole.Right - origin[0], whole.Bottom - origin[1]);
            var fits = shifted.Top - gap - (box?.Height ?? 0) >= 0 || shifted.Bottom + gap + (box?.Height ?? 0) <= roomHeight;
            if (fits || !hasCaret)
            {
                return new Android.Graphics.RectF(whole.Left, shifted.Top, whole.Right, shifted.Bottom);
            }

            return new Android.Graphics.RectF(whole.Left, caret[1] - origin[1], whole.Right, caret[3] - origin[1]);
        }

        return new Android.Graphics.RectF(caret[0], caret[1] - origin[1], caret[0] + 1, caret[3] - origin[1]);
    }

    /// <summary>Why the caret was last not avoided, written to the log once until it changes.</summary>
    private string? caretSkipLogged;

    /// <summary>Whether the open menu has moved the keyboard already: once a menu, so its keys can be reached.</summary>
    private bool movedForMenu;

    /// <summary>
    /// Apartarse también de los menús, as on Windows: a menu (seen by the
    /// menu watch, where the user turned it on) under a keyboard in a window,
    /// the keyboard moves above it where there is room, else below it, else
    /// to the side with more room, once a menu, and stays where it went.
    /// </summary>
    private void AvoidMenu(Android.Graphics.Rect menu)
    {
        if (movedForMenu || placed is not { Floating: true } || box is null || container is null || box.Height == 0 || OnHeadset
            || !KeyPlusPreferences.Global(this).GetBoolean(KeyPlusPreferences.AvoidMenusKey, true))
        {
            return;
        }

        var origin = new int[2];
        container.GetLocationOnScreen(origin);
        var at = new int[2];
        box.GetLocationOnScreen(at);
        var room = Room();
        var (menuTop, menuBottom) = (menu.Top - origin[1], menu.Bottom - origin[1]);
        var top = at[1] - origin[1];
        if (menuBottom <= top || menuTop >= top + box.Height || menu.Right <= at[0] || menu.Left >= at[0] + box.Width)
        {
            return;
        }

        var gap = Dp(CaretGapDp);
        var above = menuTop - gap - box.Height;
        var below = menuBottom + gap;
        placed.Y = above >= 0 ? above
            : below + box.Height <= room.Height ? below
            : menuTop >= room.Height - menuBottom ? 0 : room.Height - box.Height;
        movedForMenu = true;
        placed.Save();
        Place();
    }

    private void MenuGone() => movedForMenu = false;

    /// <summary>The room a keyboard in a window keeps between itself and the caret it moved away from, in dp.</summary>
    private const int CaretGapDp = 16;

    /// <summary>How near the room's bottom a floating keyboard is let go to dock, in dp.</summary>
    private const int DockReachDp = 24;

    /// <summary>Modo ventana or Modo normal chosen.</summary>
    private void SetWindowed(bool windowed)
    {
        if (panel is null || placed is null || (windowed && !CanFloat))
        {
            return;
        }

        placed.Floating = windowed;
        placed.Save();
        panel.Scale = placed.Scale;

        // The same keyboard in the other mode; designed in it, with that mode's own design: the keyboard made again with it.
        panel.ShowsFloating = windowed;
        if (panel.Keyboard is { } shown && shown.DesignFor(docked: windowed) != shown.DesignFor(docked: !windowed))
        {
            panel.Root.Post(() => SetInputView(OnCreateInputView()));
            return;
        }

        panel.Settings = PhoneSettings();
        panel.GridTiles = GridTiles();
        Place();
    }

    /// <summary>
    /// The room the keyboard stands in: the screen's width, and its height
    /// less the status and navigation bars; the navigation bar's inset
    /// (Bar), which a keyboard's window reaches under; and the height docked
    /// keys keep clear of under them (Below): the keyboard's own navigation
    /// bar, where Android draws ∨ and ⌨ (navigation_bar_frame_height, 48 dp),
    /// taller than the gesture handle's inset, as Gboard keeps clear of it;
    /// a headset draws none under its keyboard's window, so the keys keep
    /// clear of nothing there. A window is held to the room and the bar
    /// alone: held taller, Android cut it and the keys were laid out again
    /// and again.
    /// </summary>
    private (int Width, int Height, int Below, int Bar) Room()
    {
        var metrics = GetSystemService(WindowService).JavaCast<IWindowManager>()!.CurrentWindowMetrics;
        var bars = metrics.WindowInsets.GetInsetsIgnoringVisibility(WindowInsets.Type.SystemBars());
        var frame = KeyPlusPreferences.IsHeadset(this) ? 0 : Resources!.GetIdentifier("navigation_bar_frame_height", "dimen", "android");
        var below = Math.Max(bars.Bottom, frame != 0 ? Resources!.GetDimensionPixelSize(frame) : 0);
        return (metrics.Bounds.Width(), metrics.Bounds.Height() - bars.Top - bars.Bottom, below, bars.Bottom);
    }

    /// <summary>
    /// The keyboard where it stands: docked, at the bottom as wide as the
    /// screen, raised as far as Mover left it, its ground under it; in a
    /// window, where the user left it and as wide, inside the room. Editar's
    /// card, while it shows, above the keys and as wide, or under them where
    /// a window has no room above. Only what changed is laid out again.
    /// </summary>
    private void Place()
    {
        if (container is null || box is null || ground is null || panel is null || placed is null)
        {
            return;
        }

        var room = Room();
        var gap = Dp(8);
        FrameLayout.LayoutParams keys, card, under;
        if (placed.Floating)
        {
            // The first time in a window, from ⚙ or from the app's Pop-up: three
            // quarters of the screen wide, in the middle, at the bottom; the
            // standard keyboard as wide as Gboard's floating one, 52 px of 1080
            // (20 dp) clear of each side.
            if (placed.Width == 0)
            {
                placed.Width = FloatingWidth(room.Width);
                placed.X = (room.Width - placed.Width) / 2;
                placed.Y = room.Height;
            }

            var width = Math.Clamp(placed.Width, Dp(PanelPlacement.MinWidthDp), room.Width);
            panel.FitBar(width);
            var left = Math.Clamp(placed.X, 0, room.Width - width);
            var top = Math.Clamp(placed.Y, 0, Math.Max(0, room.Height - Tall(width)));
            keys = new FrameLayout.LayoutParams(width, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top | GravityFlags.Left)
            {
                LeftMargin = left,
                TopMargin = top,
            };
            card = top >= Dp(EditorRoomDp)
                ? new FrameLayout.LayoutParams(width, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom | GravityFlags.Left)
                {
                    LeftMargin = left,
                    BottomMargin = room.Height - top + gap,
                }
                : new FrameLayout.LayoutParams(width, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top | GravityFlags.Left)
                {
                    LeftMargin = left,
                    TopMargin = top + box.Height + gap,
                };
            under = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, GravityFlags.Bottom);
            Hold(room.Bar, room.Height + room.Bar);
            panel.InWindow = true;
        }
        else
        {
            // As wide as the screen, or narrower where the user made it so, a
            // finger to reach them: the ground stays as wide as the screen,
            // and the app gives way to all of it, as to any keyboard.
            var raised = placed.Lift + room.Below;
            var width = placed.DockedWidth > 0 ? Math.Clamp(placed.DockedWidth, Dp(PanelPlacement.MinWidthDp), room.Width) : room.Width;
            panel.FitBar(width);
            if (KeyPlusPreferences.IsHeadset(this))
            {
                FillHeadsetWindow(width, room.Height - raised);
            }

            // The keys' height as they are about to be laid out, not as they were: made again they had none yet, the
            // ground beside narrower keys stood under them alone, and for a frame the app showed beside them.
            var tall = Tall(width);
            keys = new FrameLayout.LayoutParams(width, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom | GravityFlags.Left)
            {
                LeftMargin = Math.Clamp(placed.DockedX, 0, room.Width - width),
                BottomMargin = raised,
            };
            card = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom)
            {
                LeftMargin = gap,
                RightMargin = gap,
                BottomMargin = raised + tall + gap,
            };
            under = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, raised + tall, GravityFlags.Bottom);
            Hold(0, 0);
            panel.InWindow = false;
        }

        // Its icon alone (not shown, for another keyboard in use): where the user dragged it, at first at
        // the bottom right; nothing under it.
        if (panel.ShowsIcon)
        {
            var (right, bottom) = IconPlace();
            keys = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom | GravityFlags.Right)
            {
                RightMargin = Math.Clamp(right, 0, Math.Max(0, room.Width - box.Width)),
                BottomMargin = room.Below + Math.Clamp(bottom, 0, Math.Max(0, room.Height - box.Height)),
            };
            under = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, GravityFlags.Bottom);
        }

        Lay(box, keys);
        Lay(panel.EditorCard, card);
        Lay(ground, under);
    }

    /// <summary>
    /// The keyboard's whole height at that width, as it wants it, measured
    /// with no room limit: as laid out it is no taller than the room left
    /// under where it stands, so a window kept by it never rose enough for
    /// its bottom (the floating bar) to show; and, not laid out yet, a height
    /// of 0 left it on the room's bottom edge, never seen.
    /// </summary>
    private int Tall(int width)
    {
        box!.Measure(
            View.MeasureSpec.MakeMeasureSpec(width, MeasureSpecMode.Exactly),
            View.MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified));
        return box.MeasuredHeight;
    }

    /// <summary>A window's usual width: the standard keyboard's as Gboard's floating one, the others three quarters of the room.</summary>
    private int FloatingWidth(int room) =>
        panel?.Mode == PanelPlacement.StandardMode ? room - (2 * Dp(FloatingMarginDp)) : room * 3 / 4;

    /// <summary>The icon's room from the screen's right and from the keyboard's navigation bar the first time, in dp.</summary>
    private const int IconMarginDp = 16;

    /// <summary>Where the icon stands, kept for the screen: from the room's right and bottom, in pixels.</summary>
    private const string IconRightPreference = "iconRight";
    private const string IconBottomPreference = "iconBottom";

    /// <summary>Where the icon stood when a drag of it started.</summary>
    private (int Right, int Bottom) iconStart;

    private (int Right, int Bottom) IconPlace() =>
        (watched?.GetInt(IconRightPreference, Dp(IconMarginDp)) ?? Dp(IconMarginDp), watched?.GetInt(IconBottomPreference, Dp(IconMarginDp)) ?? Dp(IconMarginDp));

    private void KeepIconPlace(int right, int bottom)
    {
        var room = Room();
        var size = box?.Width ?? 0;
        watched?.Edit()!
            .PutInt(IconRightPreference, Math.Clamp(right, 0, Math.Max(0, room.Width - size)))!
            .PutInt(IconBottomPreference, Math.Clamp(bottom, 0, Math.Max(0, room.Height - size)))!
            .Apply();
    }

    /// <summary>The standard keyboard's room on each side, floating the first time, in dp: Gboard's.</summary>
    private const float FloatingMarginDp = 52 / 2.625f;

    /// <summary>The room above a keyboard in a window that Editar's card takes, in dp; with less, the card stands under it.</summary>
    private const int EditorRoomDp = 140;

    /// <summary>A view laid out anew only where its place changed, for laying out is what calls <see cref="Place"/> again.</summary>
    /// <summary>
    /// The container's room under the keys and its least height, set only
    /// when they change: setting the least height asks for a layout even when
    /// it is the same, the layout placed the keyboard again (Place), and that
    /// went round about sixty times a second, a keyboard open or not.
    /// </summary>
    private void Hold(int below, int least)
    {
        if (container is null)
        {
            return;
        }

        if (container.PaddingLeft != 0 || container.PaddingTop != 0 || container.PaddingRight != 0 || container.PaddingBottom != below)
        {
            container.SetPadding(0, 0, 0, below);
        }

        if (container.MinimumHeight != least)
        {
            container.SetMinimumHeight(least);
        }
    }

    private static void Lay(View view, FrameLayout.LayoutParams layout)
    {
        if (view.LayoutParameters is FrameLayout.LayoutParams now
            && now.Width == layout.Width && now.Height == layout.Height && now.Gravity == layout.Gravity
            && now.LeftMargin == layout.LeftMargin && now.TopMargin == layout.TopMargin
            && now.RightMargin == layout.RightMargin && now.BottomMargin == layout.BottomMargin)
        {
            return;
        }

        view.LayoutParameters = layout;
    }

    /// <summary>
    /// Only the keys, and Editar's card while it shows, take touches; the
    /// rest of the keyboard's window passes them to the app. Docked, the app
    /// gives way to the keys, not to the card, which stands over it, as
    /// Gboard's; in a window, the app keeps the whole screen.
    /// </summary>
    public override void OnComputeInsets(Insets? outInsets)
    {
        base.OnComputeInsets(outInsets);
        if (outInsets is null || container is null || box is null || panel is null || placed is null || box.Height == 0)
        {
            return;
        }

        var at = new int[2];
        container.GetLocationInWindow(at);
        // In a window, or its icon alone, the app keeps all of its room.
        var top = placed.Floating || panel.ShowsIcon ? at[1] + container.Height : at[1] + box.Top;
        outInsets.ContentTopInsets = top;
        outInsets.VisibleTopInsets = top;
        outInsets.TouchableInsets = TouchableInsets.Region;
        var region = outInsets.TouchableRegion!;
        region.Set(at[0] + box.Left, at[1] + box.Top, at[0] + box.Right, at[1] + box.Bottom);
        if (!placed.Floating && !panel.ShowsIcon && ground is not null)
        {
            // Docked, the ground beside and under the keys is the keyboard's too.
            region.InvokeOp(at[0] + ground.Left, at[1] + ground.Top, at[0] + ground.Right, at[1] + ground.Bottom, Android.Graphics.Region.Op.Union!);
        }
        var card = panel.EditorCard;
        if (card.Visibility == ViewStates.Visible)
        {
            region.InvokeOp(at[0] + card.Left, at[1] + card.Top, at[0] + card.Right, at[1] + card.Bottom, Android.Graphics.Region.Op.Union!);
        }
    }

    /// <summary>
    /// A finger on the frame, a corner's grip or a long press on the
    /// keyboard: the whole moves it, in a window anywhere, docked across and
    /// up and down; the top and bottom edges make the keys larger or smaller,
    /// the side ones the keys wider or narrower (docked, within the
    /// keyboard's ground, as wide as the screen), a corner both. Kept once
    /// the finger is lifted.
    /// </summary>
    private void Adjust(KeyboardFrame.Part part, KeyPanel.Drag drag, float dx, float dy)
    {
        if (panel is null || placed is null || box?.LayoutParameters is not FrameLayout.LayoutParams layout)
        {
            return;
        }

        panel.NoteDrag(drag, before: true);
        if (drag == KeyPanel.Drag.Start)
        {
            adjustStart = (box.Left, layout.TopMargin, box.Width, placed.Lift, panel.Scale, Math.Max(1, box.Height));
        }

        var start = adjustStart;
        if (part.HasFlag(KeyboardFrame.Part.Whole) && panel.ShowsIcon)
        {
            if (drag == KeyPanel.Drag.Start)
            {
                iconStart = IconPlace();
            }

            // From the right and the bottom: dragged right or down, nearer them.
            KeepIconPlace(iconStart.Right - (int)dx, iconStart.Bottom - (int)dy);
        }
        else if (part.HasFlag(KeyboardFrame.Part.Whole))
        {
            if (placed.Floating)
            {
                (placed.X, placed.Y) = (start.X + (int)dx, start.Y + (int)dy);
            }
            else
            {
                placed.Lift = Math.Clamp(start.Lift - (int)dy, 0, Room().Height / 2);
                placed.DockedX = start.X + (int)dx;
            }
        }

        if (part.HasFlag(KeyboardFrame.Part.Top))
        {
            Resize(start.Height - dy);
            placed.Y = start.Y + (int)dy;
        }

        if (part.HasFlag(KeyboardFrame.Part.Bottom))
        {
            Resize(start.Height + dy);
        }

        if (part.HasFlag(KeyboardFrame.Part.Left))
        {
            SetWidth(start.Width - (int)dx, start.X + (int)dx);
        }

        if (part.HasFlag(KeyboardFrame.Part.Right))
        {
            SetWidth(start.Width + (int)dx, start.X);
        }

        Place();
        panel.NoteDrag(drag, before: false);
        if (drag == KeyPanel.Drag.End)
        {
            placed.Save();
            if (part == KeyboardFrame.Part.Whole && !panel.ShowsIcon && KeyPlusPreferences.Global(this).GetBoolean(KeyPlusPreferences.DockByDragKey, false))
            {
                DockOrFloat(start.Lift - (int)dy, start.Lift);
            }
        }

        void Resize(float height)
        {
            placed.Scale = Math.Clamp(start.Scale * height / start.Height, PanelPlacement.MinScale, PanelPlacement.MaxScale);
            panel.Scale = placed.Scale;
        }

        // In a window, the window's width; docked, the keys' within the ground.
        void SetWidth(int width, int left)
        {
            if (placed.Floating)
            {
                (placed.Width, placed.X) = (width, left);
            }
            else
            {
                (placed.DockedWidth, placed.DockedX) = (width, left);
            }
        }
    }

    /// <summary>Mover (<paramref name="resizing"/> false) or Redimensionar: the frame over the keyboard, with the side bars to size it; the keyboard as it is kept for Cancelar.</summary>
    private void ShowFrame(bool resizing)
    {
        if (frame is null || placed is null)
        {
            return;
        }

        frameStart = (placed.X, placed.Y, placed.Width, placed.Scale, placed.Lift, placed.DockedX, placed.DockedWidth);
        frame.Show(resizing, sides: resizing);
    }

    /// <summary>Cancelar: the keyboard as the frame found it, Restablecer undone too, the frame gone.</summary>
    private void CancelFrame()
    {
        frame?.Hide();
        if (panel is null || placed is null)
        {
            return;
        }

        (placed.X, placed.Y, placed.Width, placed.Scale, placed.Lift, placed.DockedX, placed.DockedWidth) = frameStart;
        panel.Scale = placed.Scale;
        placed.Save();
        Place();
    }

    /// <summary>Restablecer: the keys at their usual size and, in a window, three quarters of the screen wide; docked, as wide as the screen and on the bottom again.</summary>
    private void ResetSize()
    {
        if (panel is null || placed is null)
        {
            return;
        }

        placed.Scale = 1f;
        panel.Scale = 1f;
        if (placed.Floating)
        {
            placed.Width = FloatingWidth(Room().Width);
            placed.X = (Room().Width - placed.Width) / 2;
        }
        else
        {
            (placed.Lift, placed.DockedX, placed.DockedWidth) = (0, 0, 0);
        }

        placed.Save();
        Place();
    }

    private int Dp(float value) => (int)((value * Resources!.DisplayMetrics!.Density) + 0.5f);

    /// <summary>The screen's preferences the keyboard open now was made from, watched for the app's Pop-up and Reset.</summary>
    private ISharedPreferences? watched;
    private PreferencesWatch? watch;

    private void Watch(ISharedPreferences preferences)
    {
        watch ??= new PreferencesWatch(this);
        watched?.UnregisterOnSharedPreferenceChangeListener(watch);
        watched = preferences;
        preferences.RegisterOnSharedPreferenceChangeListener(watch);
        // The language and the keyboards saved are kept for every screen; the phone's preferences are those, registered once all the same.
        KeyPlusPreferences.Global(this).RegisterOnSharedPreferenceChangeListener(watch);
    }

    /// <summary>
    /// The app's Pop-up turned on or off, its Reset or designs imported, a
    /// keyboard chosen for the screen, or the language or the keyboards
    /// saved changed so that the screen shows another keyboard, or the same
    /// one otherwise designed (Tema), or its colours (Tema): the keyboard made again from what is
    /// kept now, at once. Its own changes, already in sight, are left alone.
    /// </summary>
    private void OnPreferenceChanged(ISharedPreferences preferences, string? key)
    {
        var screens = watched is not null && preferences.Equals(watched);
        var reset = screens && (key is null || key == KeyboardDesign.ImportedPreference || Keyboards.IsSelection(key));
        var popupChanged = screens && key == PanelPlacement.FloatingPreference && placed is not null && CanFloat
            && new PanelPlacement(preferences).Floating != placed.Floating;
        var keyboardChanged = ((key == KeyPlusPreferences.LanguageKey || Keyboards.IsList(key)) && ShowsAnother())
            || (KeyPlusPreferences.IsColors(key) && StandardColors.Chosen(this, StandardColors.App) != shownColors);
        if (reset || popupChanged || keyboardChanged)
        {
            panel?.Root.Post(() => SetInputView(OnCreateInputView()));
            return;
        }

        // A preference the keys follow (Preferencias' extra line, a touch felt or heard): taken at once, as a docked
        // keyboard stays in sight while it is chosen and the same field taken again starts nothing.
        if (key is not null && KeyPanel.SettingKeys.Contains(key) && panel is { } shown)
        {
            shown.Root.Post(shown.ReadSettings);
        }
    }

    /// <summary>The colours the keyboard in sight was made in (<see cref="StandardColors.Chosen"/>).</summary>
    private (bool Dark, Rgb? Key, Rgb? Accent) shownColors;

    /// <summary>
    /// A field of an application to type in: the application noted (Tema's Por app lists it, with its theme's background),
    /// and the keyboard made again at once where its colours there are not those in sight.
    /// </summary>
    private void InAppColors(string? package)
    {
        var cameTo = package != StandardColors.App;
        StandardColors.App = package is not null && package != PackageName ? package : null;
        if (StandardColors.App is { } app)
        {
            AppThemes.Seen(this, app);

            // Its colour as it shows, seen once as the application is come to (each look a screenshot), the keyboard made
            // again in it if it differs, through the preference written.
#if FIELD_COLOR
            if (cameTo && AppThemes.For(this, app).Look == AppLook.Own && KeyPlusPreferences.Global(this).GetBoolean(KeyPlusPreferences.PerAppKey, false))
            {
                MenuWatchService.Running?.SeeFieldColor(seen => AppThemes.SeenOnScreen(this, app, seen));
            }
#endif
        }

        if (panel is not null && !OnHeadset && StandardColors.Chosen(this, StandardColors.App) != shownColors)
        {
            SetInputView(OnCreateInputView());
        }
    }

    /// <summary>Whether the screen shows another keyboard in the keyboard's language than the one in sight, or the same one otherwise designed.</summary>
    private bool ShowsAnother() => !OnHeadset && panel?.Keyboard is { } shown && watched is not null
        && Keyboards.Selected(this, watched, KeyPlusPreferences.ScreenOf(this, Display?.DisplayId ?? Android.Views.Display.DefaultDisplay), KeyPlusPreferences.Language(this).Code) != shown;

    /// <summary>Tells the keyboard of its screen's preferences changing (kept as a field: Android holds its listeners weakly).</summary>
    private sealed class PreferencesWatch(KeyPlusKeyboard keyboard) : Java.Lang.Object, ISharedPreferencesOnSharedPreferenceChangeListener
    {
        public void OnSharedPreferenceChanged(ISharedPreferences? sharedPreferences, string? key)
        {
            if (sharedPreferences is not null)
            {
                keyboard.OnPreferenceChanged(sharedPreferences, key);
            }
        }
    }

    /// <summary>
    /// Whether this is a headset (Galaxy XR), which gives every keyboard a
    /// box of its own to stand in (1166 × 656 pixels on the Galaxy XR) that
    /// the user moves, and the user asked for the headset's keyboard there:
    /// the keys fill it. Else, a headset too, the phone's keyboard.
    /// </summary>
    private bool OnHeadset => KeyPlusPreferences.HeadsetKeyboard(this);

    /// <summary>
    /// The keyboard as tall as the headset's box, which sets its width: under
    /// the title bar a row of the copied texts, then the keys, every row as
    /// tall, the copied texts' too. Again at each change of shape (mode,
    /// labels, the box), until it stands so.
    /// </summary>
    private void FillBox()
    {
        if (panel is null)
        {
            return;
        }

        var box = GetSystemService(WindowService).JavaCast<IWindowManager>()?.CurrentWindowMetrics.Bounds.Height() ?? 0;
        var height = panel.Root.Height;
        var keys = panel.KeysHeight;
        if (box <= 0 || keys <= 0)
        {
            return;
        }

        // What is neither keys nor copied texts: the title bar.
        var rest = height - keys - panel.ClipboardAbove;
        var rows = keys / (float)panel.RowHeight;
        var scale = Math.Clamp((box - rest) / (rows + 1) / panel.RowHeight * panel.Scale, PanelPlacement.MinScale, PanelPlacement.MaxScale);
        var keysThen = (int)Math.Round(keys * scale / panel.Scale);
        var above = Math.Max(0, box - rest - keysThen);
        if (Math.Abs(scale - panel.Scale) < 0.005f && Math.Abs(above - panel.ClipboardAbove) <= 1)
        {
            return;
        }

        Log.Detail($"Box {box}px: {rows:0.#} rows of keys and one of copied texts, scale {panel.Scale:0.###} to {scale:0.###}, copied texts {above}px");

        // Not in the middle of the layout pass that told the sizes.
        panel.Root.Post(() =>
        {
            panel.Scale = scale;
            panel.ClipboardAbove = above;
        });
    }

    /// <summary>
    /// On a headset, not in its own box (<see cref="FillBox"/>), the keyboard's window is a box all the same (1166 × 656 px on
    /// the Galaxy XR), whose bottom a standard keyboard (Standard XR, Standard PC) left empty: its keys made as tall as fill
    /// it, as Gboard's there, the bar as it is. Measured and sized again at once, before it is drawn: sized a layout at a
    /// time, each size was drawn, and the keyboard shook as Standard XR and Standard PC were swapped.
    /// </summary>
    private void FillHeadsetWindow(int width, int room)
    {
        if (panel is not { ShowsStandard: true } || room <= 0)
        {
            return;
        }

        for (var round = 0; round < FillRounds; round++)
        {
            var tall = Tall(width);
            var keys = panel.StandardHeight;
            if (keys <= 0 || Math.Abs(room - tall) <= 1)
            {
                return;
            }

            var scale = Math.Clamp(panel.Scale * (keys + room - tall) / keys, PanelPlacement.MinScale, PanelPlacement.MaxScale);
            if (Math.Abs(scale - panel.Scale) < 0.003f)
            {
                return;
            }

            Log.Detail($"Headset's window {room}px: the standard keys {keys}px of {tall}px, scale {panel.Scale:0.###} to {scale:0.###}");
            panel.Scale = scale;
        }
    }

    /// <summary>How many times the keys are measured and sized again to fill the headset's window: the keys' height is not quite in proportion to their scale.</summary>
    private const int FillRounds = 4;

    /// <summary>
    /// On a headset, Gboard's card there (docs/tODO/photos/gboard/xr-letters.png): the keys' box rounded, 55 px on its bar of
    /// 84 (ours the bar's height), and the room around it see-through, the window's ground and the keyboard's taken away.
    /// </summary>
    private void AsHeadsetCard(View keys, View under)
    {
        var radius = Dp(KeyPanel.ToolbarDp * 55f / 84);
        keys.OutlineProvider = new RoundCard(radius);
        keys.ClipToOutline = true;
        under.Visibility = ViewStates.Invisible;
        Window?.Window?.SetBackgroundDrawable(new Android.Graphics.Drawables.ColorDrawable(Android.Graphics.Color.Transparent));
    }

    /// <summary>A view's outline, a rectangle with round corners of a radius.</summary>
    private sealed class RoundCard(float radius) : ViewOutlineProvider
    {
        public override void GetOutline(View? view, Android.Graphics.Outline? outline) => outline?.SetRoundRect(0, 0, view!.Width, view.Height, radius);
    }

    /// <summary>Never the whole screen with an editor of its own, as a keyboard is by default with the phone on its side.</summary>
    public override bool OnEvaluateFullscreenMode() => false;

    public override void OnFinishInputView(bool finishingInput)
    {
        LearnAddress();
        panel?.StopRepeat();
        panel?.HideModelWindow();
        panel?.HideVoiceHelp();
        DropDictation();
        base.OnFinishInputView(finishingInput);
    }

    /// <summary>A grip dragged up or down: the keys bigger or smaller; the width is the one Android gives the keyboard.</summary>
    private void OnResizing(KeyPanel.Corner corner, KeyPanel.Drag drag, float dx, float dy)
    {
        if (panel is null || placed is null)
        {
            return;
        }

        if (drag == KeyPanel.Drag.Start)
        {
            resizeStart = (panel.Scale, Math.Max(1, panel.Root.Height));
        }

        var fromTop = (corner & KeyPanel.Corner.Top) != 0;
        placed.Scale = Math.Clamp(
            resizeStart.Scale * (resizeStart.Height + (fromTop ? -dy : dy)) / resizeStart.Height,
            PanelPlacement.MinScale,
            PanelPlacement.MaxScale);
        panel.Scale = placed.Scale;
        if (drag == KeyPanel.Drag.End)
        {
            placed.Save();
        }
    }

    /// <summary>A↺ pressed: the keys back at their usual size.</summary>
    private void OnUsualSizeRequested()
    {
        if (panel is null || placed is null)
        {
            return;
        }

        placed.Scale = 1f;
        placed.Save();
        panel.Scale = 1f;
    }

    /// <summary>ABC, Keys or ▭ pressed: the keys take that mode's size.</summary>
    private void OnModeChanged()
    {
        if (panel is null || placed is null)
        {
            return;
        }

        placed.Mode = panel.Mode;
        panel.Scale = placed.Scale;
        ground?.SetBackgroundColor(panel.GroundColor);
        Place();
    }

    /// <summary>
    /// The standard keyboard's Enter as the field asks, as Gboard's: its
    /// action (Go, Search, Send, Next, Done) where it has one and wants it on
    /// Enter, else a new line.
    /// </summary>
    private void PerformEnter()
    {
        var options = CurrentInputEditorInfo?.ImeOptions ?? 0;
        var action = (ImeAction)((int)options & (int)ImeAction.ImeMaskAction);
        if (options.HasFlag(ImeFlags.NoEnterAction) || action is ImeAction.None or ImeAction.Unspecified)
        {
            SendKey(Keycode.Enter, MetaKeyStates.None);
            return;
        }

        ForgetSpoken("Enter");
        CurrentInputConnection?.PerformEditorAction(action);
    }

    /// <summary>A key of the keyboard's: Enter while dictating starts the dictation afresh, still listening; any other stops the microphone first.</summary>
    private void SendKey(Keycode code, MetaKeyStates meta)
    {
        if (code == Keycode.Enter)
        {
            ForgetSpoken("Enter");
        }
        else
        {
            StopForKey();
        }

        PressKey(code, meta);
    }

    /// <summary>A key sent to the field, the dictation left as it is: the keyboard's own keys after <see cref="SendKey"/>, and a spoken command's.</summary>
    private void PressKey(Keycode code, MetaKeyStates meta)
    {
        if (CurrentInputConnection is { } connection)
        {
            KeySender.Send(key => connection.SendKeyEvent(key), code, meta);
        }
    }

    private void TypeText(string text)
    {
        StopForKey();
        CurrentInputConnection?.CommitText(text, 1);
    }

    /// <summary>
    /// A key or a text typed on the keyboard while dictating, any but Enter:
    /// the microphone stops at once, as most keyboards' does (the owner,
    /// 2026-11-14), the words written so far left as they are and what was
    /// heard after them not read.
    /// </summary>
    private void StopForKey()
    {
        if (dictation is { Recording: true })
        {
            Log.Write("Voice typing: a key was typed, so the microphone stops; what it wrote stays");
            DropDictation();
        }
    }
}
