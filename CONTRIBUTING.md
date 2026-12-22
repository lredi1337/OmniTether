# Как помочь проекту

- **Нашли ошибку** — создайте [Issue](https://github.com/lredi1337/OmniTether/issues/new/choose). Об уязвимостях пишите [закрыто](SECURITY.md).
- **Хотите изменить код** — для крупных изменений сначала опишите идею в Issue, чтобы не делать лишнего.

## Перед pull request

1. Соберите проект по [инструкции](docs/BUILD.md).
2. Запустите проверки:

   ```powershell
   cd rust; cargo fmt --check; cargo clippy --all-targets; cargo test
   cd ..\android; .\gradlew.bat testDebugUnitTest
   ```

3. Если меняется протокол, обновите [его описание](protocol/PROTOCOL.md) и обе стороны, Windows и Android.
   Тестовые векторы шифрования в `rust/src/crypto.rs` и `LinkCryptoTest` должны совпадать.
4. Напишите, на каком телефоне и версии Windows вы проверили изменение.

Не добавляйте в репозиторий ключи подписи, `local.properties` и готовые exe, dll и apk.

Изменения принимаются под лицензией [GPL-3.0](LICENSE).
