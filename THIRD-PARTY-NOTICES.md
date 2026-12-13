# Сторонні компоненти

Сховок поширюється під GNU GPL версії 3 (див. [LICENSE](LICENSE)). До `Skhovok.exe` і
інсталятора входять такі сторонні компоненти зі своїми ліцензіями.

## BouncyCastle.Cryptography 2.7.0

Реалізації ДСТУ 7624:2014 «Калина», ДСТУ 7564:2014 «Купина» і Argon2id, якими
користується Сховок. https://www.bouncycastle.org

```
MIT License (https://opensource.org/licenses/MIT)

Copyright (c) 2000-2026 The Legion of the Bouncy Castle Inc. (https://www.bouncycastle.org).
Permission is hereby granted, free of charge, to any person obtaining a copy of this software and
associated documentation files (the "Software"), to deal in the Software without restriction,
including without limitation the rights to use, copy, modify, merge, publish, distribute,
sub license, and/or sell copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions: The above copyright notice and this
permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT
NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM,
DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT
OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

## .NET і Windows Forms

`Skhovok.exe` — самодостатня збірка: середовище .NET і Windows Forms вбудовано в exe.
Обидва — © .NET Foundation and Contributors, ліцензія MIT.
Повний перелік їхніх сторонніх компонентів і ліцензій:
https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT і
https://github.com/dotnet/winforms/blob/main/THIRD-PARTY-NOTICES.TXT

## Inno Setup

Інсталятор зібрано Inno Setup. Copyright (C) 1997-2026 Jordan Russell,
portions Copyright (C) 2000-2026 Martijn Laan. https://jrsoftware.org/

## Алгоритми

ДСТУ 7624:2014 («Калина») і ДСТУ 7564:2014 («Купина») — національні стандарти України,
опубліковані разом зі специфікаціями їхніх авторів. Сховок не містить тексту стандартів
і не включає еталонного коду авторів — алгоритми беруться з BouncyCastle.
