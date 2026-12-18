using System.Text;

namespace Capacitor.Models.Transcripts.Tools;

/// Splits a POSIX shell script into the words it passes to its commands, or gives up. It accepts only a script whose
/// words are fixed by its text: plain and quoted words, pipes and newlines. Anything the shell would expand, run
/// conditionally or redirect to a file makes the whole script unreadable.
static class ShellSyntax {
    const int MaxLength = 16 * 1024;
    const int MaxWords  = 1024;

    /// The script's statements in order, each a pipeline of commands, each a list of unquoted words. Null when any part
    /// of it is something else.
    public static IReadOnlyList<IReadOnlyList<string[]>>? Parse(string script) =>
        script.Length > MaxLength || script.Contains('\0') ? null : new Reader(script).Run();

    sealed class Reader(string script) {
        readonly List<IReadOnlyList<string[]>> _statements = [];
        readonly List<string>                  _command    = [];
        readonly StringBuilder                 _word       = new();

        List<string[]> _pipeline = [];
        bool           _inWord;
        bool           _quoted;
        int            _words;
        int            _at;

        public IReadOnlyList<IReadOnlyList<string[]>>? Run() {
            while (_at < script.Length)
                if (!Step(script[_at])) return null;

            return EndStatement() && _statements.Count > 0 ? _statements : null;
        }

        bool Step(char c) {
            switch (c) {
                case ' ' or '\t':
                    _at++;
                    return EndWord();
                case '\n':
                    _at++;
                    return EndStatement();
                case '|':
                    _at++;
                    return Peek() is not ('|' or '&') && EndCommand();
                case '\'':
                    return SingleQuoted();
                case '"':
                    return DoubleQuoted();
                case '\\':
                    return Escaped();
                case '>':
                    return SilencedErrors();
                case '$' or '`' or ';' or '&' or '<' or '(' or ')' or '*' or '?' or '[' or '{' or '}' or '!':
                    return false;
                case '~' or '#' or '=' when !_inWord:
                    return false;
                default:
                    if (char.IsControl(c)) return false;
                    Take(c);
                    _at++;
                    return true;
            }
        }

        bool SingleQuoted() {
            var end = script.IndexOf('\'', _at + 1);
            if (end < 0) return false;

            foreach (var c in script.AsSpan(_at + 1, end - _at - 1)) Take(c);
            _at = end + 1;
            return _inWord = _quoted = true;
        }

        bool DoubleQuoted() {
            for (_at++; _at < script.Length; _at++) {
                var c = script[_at];
                switch (c) {
                    case '"':
                        _at++;
                        return _inWord = _quoted = true;
                    case '`':
                        return false;
                    // A dollar that starts no expansion, as at the end of a pattern, stands for itself.
                    case '$' when Peek(1) is not ('"' or ' ' or '|' or ')'):
                        return false;
                    case '\\' when Peek(1) is '$' or '`' or '"' or '\\':
                        Take(script[++_at]);
                        break;
                    case '\\' when Peek(1) == '\n':
                        _at++;
                        break;
                    default:
                        Take(c);
                        break;
                }
            }

            return false;
        }

        bool Escaped() {
            if (Peek(1) is not { } next) return false;

            _at += 2;
            if (next == '\n') return true;

            Take(next);
            return _quoted = true;
        }

        /// The one redirect that changes neither what is read nor what is written: errors dropped, or sent with the output.
        bool SilencedErrors() {
            if (!_inWord || _quoted || _word.ToString() != "2") return false;

            var rest   = script.AsSpan(_at);
            var length = rest.StartsWith(">/dev/null") ? ">/dev/null".Length
                       : rest.StartsWith("> /dev/null") ? "> /dev/null".Length
                       : rest.StartsWith(">&1") ? ">&1".Length
                                                : 0;
            if (length == 0 || Peek(length) is not (null or ' ' or '\t' or '\n' or '|')) return false;

            _at += length;
            _word.Clear();
            _inWord = false;
            return true;
        }

        char? Peek(int ahead = 0) => _at + ahead < script.Length ? script[_at + ahead] : null;

        void Take(char c) {
            _word.Append(c);
            _inWord = true;
        }

        bool EndWord() {
            if (!_inWord) return true;

            _command.Add(_word.ToString());
            _word.Clear();
            _inWord = _quoted = false;
            return ++_words <= MaxWords;
        }

        bool EndCommand() {
            if (!EndWord() || _command.Count == 0) return false;

            _pipeline.Add([.. _command]);
            _command.Clear();
            return true;
        }

        /// An empty line is no statement, but a pipe with nothing after it is an unfinished one.
        bool EndStatement() {
            if (!EndWord()) return false;
            if (_command.Count == 0) return _pipeline.Count == 0;
            if (!EndCommand()) return false;

            _statements.Add(_pipeline);
            _pipeline = [];
            return true;
        }
    }
}
