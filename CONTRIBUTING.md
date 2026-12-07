# Разработка SwitchGuard

## Перед изменениями

- Используйте отдельную ветку и описывайте изменения в Pull Request.
- Не добавляйте рабочие базы, community, пароли, локальные конфиги и журналы оборудования.
- Для разработки используйте демонстрационный режим и отдельную папку данных через `SWITCHGUARD_DATA`.

## Проверка

```bash
dotnet test SwitchGuard.slnx
npm ci --ignore-scripts
```

Браузерные проверки используют Chromium. Запустите отдельный экземпляр демостенда со свежей тестовой базой; проверки меняют виртуальные порты и настройки:

```bash
SWITCHGUARD_DATA=/tmp/switchguard-browser-test ./scripts/run.sh
# В другом терминале (для независимых сценариев при необходимости новая база):
node tests/browser-smoke.cjs
node tests/topology-browser.cjs
node tests/features-browser.cjs
node tests/security-browser.cjs
node tests/client-inventory-browser.cjs
```

`CHROMIUM_PATH` задаёт путь Chromium, `SWITCHGUARD_TEST_URL` — адрес тестового сервера. Браузерные проверки нельзя запускать на рабочем экземпляре стенда.

## Выпуск версии

1. Обновите changelog и документацию.
2. Выполните подходящие C# и браузерные проверки.
3. Соберите Windows Portable: `./scripts/publish-windows-portable.sh`.
4. Проверьте содержимое ZIP: внутри не должно быть пользовательских данных или секретов.
5. Создайте тег на коммите этой версии и GitHub Release; приложите Portable ZIP и SHA-256.
6. Обновите `docs/releases.json` и ссылку на актуальную версию в README.

Новые теги версий должны обозначать реальные исходники этих версий. Привязка старых архивных релизов к импортному коммиту — только документированное исключение при первоначальном переносе.
