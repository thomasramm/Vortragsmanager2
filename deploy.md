# Vortragsmanager DeLuxe 2 veröffentlichen

Diese Anleitung führt vom fertigen Quellcode zu einer direkt verteilbaren Windows-Version, einer signierten Android-APK und einer iPhone-IPA für Sideloadly. Die Schritte 1 bis 5 gelten für jede Version. 

| Plattform | Erstellen | Was du weitergibst |
| --- | --- | --- |
| Windows x64 | PowerShell, Schritt 2 | ZIP mit dem vollständigen Ordner einschließlich `Vortragsmanager.exe` |
| Android | PowerShell, Schritt 3 | Signierte `.apk` |
| iOS | Codemagic, Schritt 4 | `Vortragsmanager-iOS.ipa` zur Signierung mit Sideloadly |
| iOS und macOS | Codemagic, Abschnitt TestFlight | Einladung über App Store Connect |

Der aktuelle [Codemagic-Workflow](codemagic.yaml) für Android erzeugt ein **AAB** für Google Play. Für eine APK auf Codemagic gibt es am Ende eine optionale Anleitung.

## TestFlight für iOS und macOS

Nach Schritt 1 kannst du die Apple-Builds unabhängig von den Schritten 2 bis 5 starten. Die Workflows laden signierte Pakete zu App Store Connect hoch. Sie starten keine externe Betaprüfung und keine öffentliche Veröffentlichung.

1. Prüfe in App Store Connect die Bundle-ID `de.thomasramm.vortragsmanager` für beide Plattformen und in Codemagic die Integration `Vortragsmanager-Apple`.
2. Der Apple-API-Schlüssel dient der Anmeldung. Zum Signieren benötigt Codemagic zusätzlich einen RSA-Schlüssel. Wenn bereits ein passender privater Zertifikatsschlüssel existiert, verwende diesen dauerhaft. Andernfalls einmalig in PowerShell mit Git für Windows erzeugen und in die Zwischenablage kopieren.

   ```powershell
   & "C:\Program Files\Git\usr\bin\openssl.exe" genrsa -traditional 2048 | Set-Clipboard
   ```

3. In Codemagic unter **Applications → Vortragsmanager2 → Environment variables** die Variable `CERTIFICATE_PRIVATE_KEY` mit dem vollständigen PEM-Inhalt einschließlich Kopf- und Fußzeile als **Secure** in der Gruppe `apple_signing` speichern. Den Schlüssel sicher sichern, die Zwischenablage leeren und den Schlüssel nie ins Repository übernehmen.
4. Unter **Start new build** den aktualisierten Branch und zuerst **Vortragsmanager iOS TestFlight** wählen. Nach dem ersten Lauf **Vortragsmanager macOS TestFlight** separat starten. Codemagic ruft Signaturdateien ab und erstellt fehlende Zertifikate und Profile, sofern der API-Schlüssel die Berechtigung besitzt. Die Buildnummer kommt aus `PROJECT_BUILD_NUMBER`. Der Mac-Workflow setzt `TargetFrameworks` beim Build auf `net10.0-maccatalyst`.
5. In **App Store Connect → Vortragsmanager DeLuxe 2 → TestFlight** die Verarbeitung abwarten, gegebenenfalls Exportfragen beantworten und den jeweiligen Build einer internen Testgruppe zuweisen. Bei aktivierter automatischer Verteilung der Gruppe die Zuweisung prüfen.

## 1. Version vorbereiten und auf GitHub bereitstellen

### Voraussetzungen auf dem Windows-Rechner

- .NET 10 SDK 
- MAUI-Workload für Windows und Android
- Android SDK und ein passendes JDK. (Visual Studio Installer mit der Workload für .NET MAUI und Android).
- Den bisherigen Android-Signaturschlüssel, seinen Alias und die zugehörigen Kennwörter. 

### Vor jeder Veröffentlichung

1. Im Projektordner PowerShell öffnen. Alle folgenden PowerShell-Blöcke in derselben Sitzung ausführen. 

   ```powershell
   Set-Location 'C:\Daten\Thomas\Projekte\Vortragsmanager2'
   $ErrorActionPreference = 'Stop'
   $projekt = '.\Vortragsmanager\Vortragsmanager.csproj'
   git status --short --branch
   dotnet --version
   dotnet workload list
   dotnet workload restore $projekt
   ```

2. In [Vortragsmanager.csproj](Vortragsmanager/Vortragsmanager.csproj) die Versionsnummern aktualisieren. Beispiel für eine Folgeversion, sofern Build 2 noch frei ist:

   ```xml
   <ApplicationDisplayVersion>2.0.1</ApplicationDisplayVersion>
   <ApplicationVersion>2</ApplicationVersion>
   ```

   - `ApplicationDisplayVersion` ist die sichtbare Version.
   - `ApplicationVersion` ist eine ganze Zahl. Für Android höher wählen als bei der letzten verteilten Version. Bei bisherigen Codemagic-Builds auch deren verwendete Buildnummer prüfen.

3. In [Changelog.md](Changelog.md) den neuen Abschnitt einfügen. Die App liest die Änderungen vom Branch `main` auf GitHub.

## 2. Windows – EXE und ZIP erstellen

Im Projekt ist die normale Windows-Ausgabe ohne MSIX eingerichtet. Der folgende Aufruf nimmt die .NET- und Windows-App-SDK-Laufzeit mit. Das Skript [Microsoft-Store-Paket.ps1](Microsoft-Store-Paket.ps1) ist für den separaten Store-Weg vorgesehen.

```powershell
$win = Join-Path $ziel 'Windows-x64'
dotnet publish $projekt -c Release -f net10.0-windows10.0.19041.0 -o $win -p:RuntimeIdentifierOverride=win-x64 -p:WindowsPackageType=None -p:SelfContained=true -p:WindowsAppSDKSelfContained=true -p:EnableSourceLink=false
if ($LASTEXITCODE -ne 0) { throw 'Windows-Build fehlgeschlagen' }
Get-Item (Join-Path $win 'Vortragsmanager.exe')
Compress-Archive -Path $win -DestinationPath (Join-Path $ziel "Vortragsmanager-$version-Windows-x64.zip")
```

**Test:** ZIP in einen neuen Ordner entpacken und darin `Windows-x64\Vortragsmanager.exe` starten. Die DLLs, Ressourcen und Unterordner müssen neben der EXE bleiben. Verteile die ganze ZIP. Dieser Aufruf erzeugt keinen Installer und führt keine zusätzliche EXE-Signierung aus.

[Microsoft-Anleitung zur Windows-Ausgabe ohne MSIX](https://learn.microsoft.com/en-us/dotnet/maui/windows/deployment/publish-unpackaged-cli?view=net-maui-10.0)

## 3. Android – signierte APK erstellen

Pfad und Alias im Beispiel durch die Werte des bisherigen Schlüssels ersetzen. Mit `keytool -list -keystore <Pfad>` kannst du den Alias nachsehen. Wenn der Schlüssel nur im Codemagic-Team verfügbar ist, nutze die Variante im Anhang.

```powershell
$android = Join-Path $ziel 'Android'
$keystore = 'C:\Schluessel\vortragsmanager.keystore'
$keyAlias = 'DEIN_ALIAS'
if (!(Test-Path -LiteralPath $keystore)) { throw 'Keystore-Pfad prüfen' }
try {
    $env:VM_STORE_PASS = (Get-Credential -UserName 'Keystore' -Message 'Keystore-Kennwort eingeben').GetNetworkCredential().Password
    $env:VM_KEY_PASS = (Get-Credential -UserName $keyAlias -Message 'Schlüsselkennwort eingeben').GetNetworkCredential().Password
    dotnet publish $projekt -c Release -f net10.0-android -o $android -p:AndroidPackageFormats=apk -p:AndroidKeyStore=true "-p:AndroidSigningKeyStore=$keystore" "-p:AndroidSigningKeyAlias=$keyAlias" -p:AndroidSigningStorePass=env:VM_STORE_PASS -p:AndroidSigningKeyPass=env:VM_KEY_PASS -p:EnableSourceLink=false
    if ($LASTEXITCODE -ne 0) { throw 'Android-Build fehlgeschlagen' }
} finally {
    Remove-Item Env:VM_STORE_PASS, Env:VM_KEY_PASS -ErrorAction SilentlyContinue
}
$apk = Get-Item (Join-Path $android 'de.thomasramm.vortragsmanager-Signed.apk')
Copy-Item $apk.FullName (Join-Path $ziel "Vortragsmanager-$version-Android.apk")
```

**Vor dem Update** die lokale Datenbank sichern (siehe Schritt 5). Die signierte APK auf das Android-Gerät kopieren und öffnen. Alternativ bei eingerichtetem Android Debug Bridge und verbundenem Testgerät `adb install -r "$($apk.FullName)"` verwenden. Bei einer Update-Fehlermeldung zuerst Signatur und Buildnummer prüfen. Bei Google Play App Signing kann der auf dem Gerät verwendete App-Signaturschlüssel vom Upload-Schlüssel abweichen. Vor einer Deinstallation die lokale Datenbank exportieren.

[Microsoft-Anleitung zur Android-Signierung](https://learn.microsoft.com/en-us/dotnet/maui/android/deployment/publish-cli?view=net-maui-10.0)

## 4. iOS – IPA auf Codemagic erstellen

Die Konfiguration **codemagic.yaml** liegt im Stammverzeichnis von `main`. Falls die Workflows fehlen, Branch prüfen und die Konfiguration neu laden.
Für den vorhandenen Sideloadly-Workflow sind keine Apple-Zertifikate oder Provisioning Profiles auf Codemagic erforderlich. Die Signierung erfolgt später auf dem eigenen Rechner.

### Bei jeder neuen Version

1. **Applications → Vortragsmanager2 → Start new build** öffnen. Beim ersten Mal kann der Button **Start your first build** heißen.
2. Im Dialog **Specify build configuration** die Option **Build branch** und den Branch **main** wählen.
3. Als Workflow **Vortragsmanager iOS IPA (Sideloadly)** (`ios-sideloadly`) auswählen. Der Workflow **Vortragsmanager iOS Simulator** liefert eine Simulator-ZIP, die sich auf dem iPhone nicht verwenden lässt.
4. **Start new build** anklicken. Auf der Build-Seite die Commit-ID mit Schritt 1 vergleichen. Bei abweichendem Stand den richtigen Commit auf GitHub prüfen und den Build neu starten.
5. Nach erfolgreichem Build auf der Build-Seite **Artifacts** öffnen und **Vortragsmanager-iOS.ipa** herunterladen. Der Pfad im Build lautet `artifacts/Vortragsmanager-iOS.ipa`. Die Datei im Versionsordner aus Schritt 1 ablegen. Bei Download in den Standardordner geht das so:

   ```powershell
   Copy-Item "$HOME\Downloads\Vortragsmanager-iOS.ipa" (Join-Path $ziel 'Vortragsmanager-iOS.ipa')
   ```

7. Bei einem Fehler den ersten roten Schritt öffnen. Bei SDK- oder Xcode-Fehlern die in [codemagic.yaml](codemagic.yaml) festgelegten Werte für `xcode`, `DOTNET_SDK_VERSION` und `DOTNET_WORKLOAD_VERSION` mit der Build-Ausgabe abgleichen. Änderungen an der YAML-Datei vor dem nächsten Versuch auf GitHub bereitstellen.

### Auf dem iPhone testen

Die IPA ist **unsigniert**. Sie ist für Sideloadly bestimmt und kein App-Store- oder TestFlight-Paket.

1. App [Sideloadly](https://sideloadly.io/) auf dem Entwicklungs-Rechner öffnen. iPhone verbinden, entsperren und bei Bedarf dem Rechner vertrauen.
2. Das iPhone auswählen und die heruntergeladene IPA in Sideloadly ziehen. 3. **Start** anklicken und die angezeigten Anmeldeschritte abschließen. Bei Bedarf auf dem iPhone unter **Einstellungen → Allgemein → VPN und Geräteverwaltung** dem eigenen Entwicklerprofil vertrauen und unter **Datenschutz & Sicherheit** den Entwicklermodus aktivieren.
4. App starten. Bei kostenlosen Apple Accounts ist die Signierung üblicherweise nach sieben Tagen zu erneuern. Dafür kann dieselbe IPA erneut signiert werden.

[Codemagic-Anleitung zum manuellen Build](https://docs.codemagic.io/getting-started/yaml/) · [Sideloadly-FAQ](https://sideloadly.io/faq.html)

## 5. Freigabe prüfen und Dateien bereitstellen

```powershell
$dateien = @(
    (Join-Path $ziel "Vortragsmanager-$version-Windows-x64.zip")
    (Join-Path $ziel "Vortragsmanager-$version-Android.apk")
    (Join-Path $ziel 'Vortragsmanager-iOS.ipa')
)
Get-Item -LiteralPath $dateien | Select-Object Name, Length
Get-FileHash -LiteralPath $dateien -Algorithm SHA256
```

Für die Weitergabe diese drei Dateien bereitstellen. Optional unter [GitHub Releases](https://github.com/thomasramm/Vortragsmanager2/releases) **Draft a new release** wählen, Tag wie `v2.0.1` am geprüften Commit anlegen, Änderungen aus dem Changelog übernehmen und die drei Dateien anhängen. Auf das Entpacken der Windows-ZIP und die Signierung der IPA hinweisen. Sichtbarkeit prüfen, dann **Publish release** wählen. 
