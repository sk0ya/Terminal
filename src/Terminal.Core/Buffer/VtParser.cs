using System.Text;

namespace Terminal.Buffer;

/// <summary>
/// Stateful recognizer for VT control sequences. It owns only parsing state; terminal semantics
/// remain with <c>AnsiTerminalBuffer</c> through explicit callbacks.
/// </summary>
internal sealed class VtParser(
    Action<char> control,
    Action<char> escape,
    Action<char, string> csi,
    Action<string> osc,
    Action<string> dcs,
    Action<int, char> charset,
    Action<char> decLineSize,
    Action<string>? apc = null)
{
    /// <summary>
    /// Private OSC that brackets a replayed snapshot. Marks and command lines that arrive inside it
    /// are history being redrawn, not things happening now, so the view records them as positions
    /// but does not report them as fresh activity.
    /// </summary>
    internal const string ReplayOscCommand = "7770";

    internal const int MaxControlStringLength = 64 * 1024;
    // Inline image payloads (sixel DCS and kitty graphics APC) are routinely larger than any other
    // control string. Only those two states get the raised budget, so an unterminated OSC - a
    // truncated hyperlink, or a binary file sent to the tty - still aborts after 64 KB.
    internal const int MaxImageControlStringLength = 16 * 1024 * 1024;

    private readonly StringBuilder _sequence = new();
    private int _controlStringLimit = MaxControlStringLength;
    private State _state;
    private int _charsetTarget;

    public bool IsNormal => _state == State.Normal;

    public void Reset()
    {
        _state = State.Normal;
        _charsetTarget = 0;
        _sequence.Clear();
    }

    public void Process(char ch)
    {
        if (ch is ('\u0018' or '\u001a') && _state >= State.Csi)
        {
            Abort();
            return;
        }

        switch (_state)
        {
            case State.Normal:
                ProcessNormal(ch);
                break;
            case State.Escape:
                ProcessEscape(ch);
                break;
            case State.Charset:
                charset(_charsetTarget, ch);
                _state = State.Normal;
                break;
            case State.DecLineSize:
                decLineSize(ch);
                _state = State.Normal;
                break;
            case State.ControlString:
                ProcessControlString(ch);
                break;
            case State.ControlStringEscape:
                // PM and SOS are unsupported, so their content must remain opaque even when an ESC is
                // not followed by the ST terminator. APC has a separate image-aware state.
                _state = ch == '\\' ? State.Normal : State.ControlString;
                if (_state == State.ControlString)
                {
                    ProcessControlString(ch);
                }

                break;
            case State.Csi:
                ProcessCsi(ch);
                break;
            case State.Osc:
                ProcessOsc(ch);
                break;
            case State.OscEscape when ch == '\\':
                Finish(osc);
                break;
            case State.OscEscape:
                _state = State.Escape;
                ProcessEscape(ch);
                break;
            case State.Dcs or State.DcsIntermediate or State.DcsPassthrough:
                ProcessDcs(ch);
                break;
            case State.DcsEscape:
                ProcessPayloadEscape(ch, dcs, State.DcsPassthrough);
                break;
            case State.Apc:
                ProcessPayload(ch, apc, State.ApcEscape);
                break;
            case State.ApcEscape:
                ProcessPayloadEscape(ch, apc, State.Apc);
                break;
        }
    }

    private void ProcessNormal(char ch)
    {
        switch (ch)
        {
            case '\u001b':
                _state = State.Escape;
                return;
            case '\u009b':
                Begin(State.Csi);
                return;
            case '\u009d':
                Begin(State.Osc);
                return;
            case '\u0090':
                Begin(State.Dcs);
                return;
            // SOS (0x98) and PM (0x9e) stay opaque; only APC (0x9f) carries kitty graphics. This
            // must agree with the ESC-form dispatch below.
            case '\u0098':
            case '\u009e':
                Begin(State.ControlString);
                return;
            case '\u009f':
                Begin(State.Apc);
                return;
            case '\u009c':
                return;
            default:
                control(ch);
                return;
        }
    }

    private void ProcessEscape(char ch)
    {
        switch (ch)
        {
            case 'P':
                Begin(State.Dcs);
                return;
            case '[':
                Begin(State.Csi);
                return;
            case ']':
                Begin(State.Osc);
                return;
            case '(' or ')' or '*' or '+':
                _charsetTarget = ch - '(';
                _state = State.Charset;
                return;
            case '#':
                _state = State.DecLineSize;
                return;
            case '^' or 'X':
                Begin(State.ControlString);
                return;
            case '_':
                Begin(State.Apc);
                return;
            default:
                escape(ch);
                _state = State.Normal;
                return;
        }
    }

    private void ProcessCsi(char ch)
    {
        if (ch == '\u001b')
        {
            _sequence.Clear();
            _state = State.Escape;
            return;
        }

        if (ch is >= '@' and <= '~')
        {
            Finish(parameters => csi(ch, parameters));
            return;
        }

        _sequence.Append(ch);
    }

    private void ProcessOsc(char ch)
    {
        if (ch == '\a')
        {
            Finish(osc);
            return;
        }

        ProcessPayload(ch, osc, State.OscEscape);
        // OSC 1337;File= carries a base64 image, which legitimately runs past the ordinary control
        // string budget. So does OSC 7770 — the replay bracket of a VT snapshot also carries the images
        // that were on the screen (see AnsiTerminalBuffer.VtSnapshot). The command number is everything
        // before the first ';', so the decision can be made as soon as that separator arrives - every
        // other OSC keeps the 64 KB cap.
        if (ch == ';' && (SequenceIs("1337;") || SequenceIs(ReplayOscCommand + ";")))
        {
            _controlStringLimit = MaxImageControlStringLength;
        }
    }

    private bool SequenceIs(string text) => _sequence.Length == text.Length && _sequence.Equals(text);

    // Parameters, then intermediates, then the final character; everything after that is the payload.
    private void ProcessDcs(char ch)
    {
        if (_state == State.DcsPassthrough || ch is '\u009c' or '\u001b')
        {
            ProcessPayload(ch, dcs, State.DcsEscape);
            return;
        }

        State? next = ch switch
        {
            >= '\x20' and <= '\x2f' => State.DcsIntermediate,
            >= '\x30' and <= '\x3f' when _state == State.Dcs => State.Dcs,
            >= '\x40' and <= '\x7e' => State.DcsPassthrough,
            _ => null
        };
        if (next is not { } state || !TryAppend(ch))
        {
            return;
        }

        _state = state;
        // 'q' is sixel, which is the only DCS whose payload needs the raised budget.
        if (state == State.DcsPassthrough && ch == 'q')
        {
            _controlStringLimit = MaxImageControlStringLength;
        }
    }

    private void ProcessPayload(char ch, Action<string>? received, State escape)
    {
        switch (ch)
        {
            case '\u009c':
                Finish(received);
                break;
            case '\u001b':
                _state = escape;
                break;
            default:
                TryAppend(ch);
                break;
        }
    }

    /// <summary>After an ESC inside a payload: the ST terminator, or part of the payload.</summary>
    private void ProcessPayloadEscape(char ch, Action<string>? received, State resume)
    {
        if (ch == '\\')
        {
            Finish(received);
        }
        else if (TryAppend('\u001b', ch))
        {
            _state = resume;
        }
    }

    private void Finish(Action<string>? received)
    {
        received?.Invoke(_sequence.ToString());
        _state = State.Normal;
    }

    private void ProcessControlString(char ch)
    {
        if (ch == '\u009c')
        {
            _state = State.Normal;
        }
        else if (ch == '\u001b')
        {
            _state = State.ControlStringEscape;
        }
    }

    private bool TryAppend(params ReadOnlySpan<char> characters)
    {
        if (_sequence.Length > _controlStringLimit - characters.Length)
        {
            Abort();
            return false;
        }

        _sequence.Append(characters);
        return true;
    }

    private void Abort()
    {
        _sequence.Clear();
        _state = State.Normal;
    }

    private void Begin(State state)
    {
        _sequence.Clear();
        _state = state;
        _controlStringLimit = state == State.Apc ? MaxImageControlStringLength : MaxControlStringLength;
    }

    private enum State
    {
        Normal,
        Escape,
        Charset,
        DecLineSize,
        ControlString,
        ControlStringEscape,
        // CAN and SUB cancel from here on.
        Csi,
        Osc,
        OscEscape,
        Dcs,
        DcsIntermediate,
        DcsPassthrough,
        DcsEscape,
        Apc,
        ApcEscape
    }
}
