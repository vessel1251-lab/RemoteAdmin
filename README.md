# RemoteAdmin

Портативний менеджер підключень до віддаленого робочого столу в стилі Sysinternals.
Запускає вбудований клієнт Windows: `mstsc /admin /v:host`.

- один `.exe`, без встановлення (потрібен .NET Framework 4.x — є у Windows 10/11);
- групи серверів, швидке підключення, перевірка порту RDP;
- підключення з `/admin`, повний екран, усі монітори, `/public`;
- пароль за бажанням — у Диспетчері облікових даних Windows (не у файлі);
- імпорт з RDCMan (`.rdg`) і з файлів `.rdp`.

## Встановлення на інший ПК

```powershell
git clone https://github.com/vessel1251-lab/RemoteAdmin.git
cd RemoteAdmin
.\RemoteAdmin.exe
```

Усі команди нижче виконуйте з теки `RemoteAdmin` (після `cd RemoteAdmin`).

Якщо Windows показує «Windows захистила ваш ПК» — **Докладніше → Усе одно запустити** (програма не підписана).

### Оновлення

```powershell
cd RemoteAdmin
git pull
```

Список серверів (`RemoteAdmin.xml`) не потрапляє в репозиторій (`.gitignore`), тому `git pull` його не чіпає.

### Зібрати `.exe` з коду

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Використовується компілятор C#, що є у Windows (`%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`).

## Перенесення серверів з RDCMan

У програмі: **File → Import from RDCMan (.rdg)...** Вікно одразу відкриває файл, який
пам'ятає RDCMan на цьому ПК (або тека «Документи»). Можна вибрати кілька `.rdg`.
Сервери, що вже є у списку, пропускаються.

Те саме скриптом (RemoteAdmin має бути закритий; команду виконувати **з теки `RemoteAdmin`**):

```powershell
cd RemoteAdmin
powershell -ExecutionPolicy Bypass -File .\import-rdcman.ps1 -Rdg "C:\шлях\до\файлу.rdg"
```

## Гарячі клавіші

| Клавіша | Дія |
|---|---|
| Enter / подвійний клік | підключитись |
| Ctrl+Enter | підключитись з `/admin` |
| Shift+Enter | звичайний сеанс |
| Ctrl+N | додати сервер |
| F2 | властивості |
| F5 / Ctrl+F5 | перевірити порт (вибрані / всі) |
| Ctrl+F | фільтр |
