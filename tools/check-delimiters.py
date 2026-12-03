"""A deliberately small C# brace/paren/bracket balance check.

It exists because no compiler is available in this workspace: it proves the delimiters balance,
which is the mistake a hand-edited file actually makes. It does not prove the file compiles.
"""
import glob
import sys

PAIRS = {'{': '}', '(': ')', '[': ']'}
CLOSERS = {v: k for k, v in PAIRS.items()}


def scan(path):
    text = open(path, encoding='utf-8').read()
    problems = []
    stack = []
    line = 1
    i = 0
    n = len(text)

    while i < n:
        ch = text[i]

        # --- line comment ---
        if ch == '/' and i + 1 < n and text[i + 1] == '/':
            i = text.find('\n', i)
            if i < 0:
                break
            continue

        # --- block comment ---
        if ch == '/' and i + 1 < n and text[i + 1] == '*':
            end = text.find('*/', i + 2)
            if end < 0:
                problems.append(f'{path}:{line}: unterminated block comment')
                break
            line += text.count('\n', i, end)
            i = end + 2
            continue

        # --- string literal ---
        if ch == '"':
            prefix = text[i - 1] if i and text[i - 1] in '$@' else ''
            run = 0
            while i + run < n and text[i + run] == '"':
                run += 1

            if run >= 3 and prefix != '$':            # raw string: closer is a fixed run
                closer = '"' * run
                end = text.find(closer, i + run)
                end = n if end < 0 else end
                line += text.count('\n', i, end)
                i = end + run
                continue

            if prefix in ('$', '$@', '@$'):           # interpolated: holes may nest braces
                i += run
                while i < n:
                    if text[i] == '\\':
                        i += 2
                    elif text[i] == '{':
                        depth = 1
                        i += 1
                        while i < n and depth:
                            depth += (text[i] == '{') - (text[i] == '}')
                            line += text[i] == '\n'
                            i += 1
                    elif text[i] == '"':
                        i += 1
                        break
                    else:
                        line += text[i] == '\n'
                        i += 1
                continue

            if prefix == '@' and run == 1:            # verbatim: "" is an escaped quote
                i += 1
                while i < n:
                    if text[i] == '"' and text[i + 1:i + 2] == '"':
                        i += 2
                    elif text[i] == '"':
                        i += 1
                        break
                    else:
                        line += text[i] == '\n'
                        i += 1
                continue

            if run == 1:                              # ordinary literal
                i += 1
                while i < n:
                    if text[i] == '\\':
                        i += 2
                    elif text[i] == '"':
                        i += 1
                        break
                    else:
                        line += text[i] == '\n'
                        i += 1
                continue

            # Two in a row close a literal and open another (`""` or `","`): step over both.
            i += run
            continue

        # --- character literal ---
        if ch == "'":
            i += 1
            while i < n:
                if text[i] == '\\':
                    i += 2
                elif text[i] == "'":
                    i += 1
                    break
                else:
                    i += 1
            continue

        # --- delimiters ---
        if ch in PAIRS:
            stack.append((ch, line))
        elif ch in CLOSERS:
            if stack and stack[-1][0] == CLOSERS[ch]:
                stack.pop()
            else:
                problems.append(f'{path}:{line}: unexpected {ch!r}')
        line += ch == '\n'
        i += 1

    for ch, opened in stack:
        problems.append(f'{path}:{opened}: unclosed {ch!r}')

    return problems


def main():
    paths = sys.argv[1:] or sorted(
        glob.glob('Web.Monitoring/**/*.cs', recursive=True)
        + glob.glob('Web.Monitoring.Tests/**/*.cs', recursive=True))
    problems = [p for f in paths for p in scan(f)]
    print('\n'.join(problems) if problems else f'{len(paths)} files: every delimiter balances')
    return 1 if problems else 0


if __name__ == '__main__':
    raise SystemExit(main())
