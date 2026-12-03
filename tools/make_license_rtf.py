"""Converts installer/License.txt (light markdown: '# ' / '## ' headings) into installer/License.rtf for the MSI wizard."""
import sys


def esc(text: str) -> str:
    out = []
    for ch in text:
        if ch in '\\{}':
            out.append('\\' + ch)
        elif ord(ch) > 127:
            code = ord(ch)
            out.append(f'\\u{code if code < 32768 else code - 65536}?')
        else:
            out.append(ch)
    return ''.join(out)


def main(src: str, dst: str) -> None:
    parts = [r'{\rtf1\ansi\ansicpg1250\deff0{\fonttbl{\f0\fswiss Segoe UI;}}\viewkind4\uc1\pard\sa120\f0\fs18 ']
    for line in open(src, encoding='utf-8').read().splitlines():
        if line.startswith('## '):
            parts.append(r'\b\fs20 ' + esc(line[3:]) + r'\b0\fs18\par ')
        elif line.startswith('# '):
            parts.append(r'\b\fs26 ' + esc(line[2:]) + r'\b0\fs18\par ')
        elif line.strip():
            parts.append(esc(line) + r'\par ')
    parts.append('}')
    open(dst, 'w', encoding='ascii').write(''.join(parts))


if __name__ == '__main__':
    main(sys.argv[1], sys.argv[2])
