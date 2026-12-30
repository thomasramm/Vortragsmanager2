# Vortragsmanager DeLuxe 2 veröffentlichen

| Plattform | Erstellen | zum testen |
| --- | --- | --- |
| Windows x64 | PowerShell, Schritt 2 | ZIP mit dem vollständigen Ordner einschließlich `Vortragsmanager.exe` |
| Android | PowerShell, Schritt 3 | Signierte `.apk` |
| iOS | Codemagic, Schritt 4 | `Vortragsmanager.ipa` zur Übertragung mit Sideloadly |
| iOS und macOS | Codemagic, Schritt 4 | n.a. |

Der aktuelle [Codemagic-Workflow](codemagic.yaml) für Android erzeugt ein **AAB** für Google Play. 

## Einmalige, Initiale Konfiguration

1. Prüfe in App Store Connect die Bundle-ID `de.thomasramm.vortragsmanager` für beide Plattformen und in Codemagic die Integration `Vortragsmanager-Apple`.
2. Der Apple-API-Schlüssel dient der Anmeldung. Zum Signieren benötigt Codemagic zusätzlich einen RSA-Schlüssel. Wenn bereits ein passender privater Zertifikatsschlüssel existiert, verwende diesen. Andernfalls einmalig in PowerShell mit Git für Windows erzeugen und in die Zwischenablage kopieren.

   ```powershell
   & "C:\Program Files\Git\usr\bin\openssl.exe" genrsa -traditional 2048 | Set-Clipboard
   ```

3. In Codemagic unter **Applications → Vortragsmanager2 → Environment variables** die Variable `CERTIFICATE_PRIVATE_KEY` mit dem vollständigen PEM-Inhalt einschließlich Kopf- und Fußzeile als **Secure** in der Gruppe `apple_signing` speichern. Den Schlüssel sicher sichern, die Zwischenablage leeren und den Schlüssel nie ins Repository übernehmen.

5. In **App Store Connect → Vortragsmanager DeLuxe 2 → TestFlight** die Verarbeitung abwarten, gegebenenfalls Exportfragen beantworten und den jeweiligen Build einer internen Testgruppe zuweisen. Bei aktivierter automatischer Verteilung der Gruppe die Zuweisung prüfen.

## 1. Version vorbereiten und auf GitHub bereitstellen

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

Im Projekt ist die normale Windows-Ausgabe ohne MSIX eingerichtet. Der folgende Aufruf nimmt die .NET- und Windows-App-SDK-Laufzeit mit. Das Skript [Microsoft-Store-Paket.ps1](Microsoft-Store-Paket.ps1) ist für den Store-Weg vorgesehen.

```powershell
$win = Join-Path $ziel 'Windows-x64'
dotnet publish $projekt -c Release -f net10.0-windows10.0.19041.0 -o $win -p:RuntimeIdentifierOverride=win-x64 -p:WindowsPackageType=None -p:SelfContained=true -p:WindowsAppSDKSelfContained=true -p:EnableSourceLink=false
if ($LASTEXITCODE -ne 0) { throw 'Windows-Build fehlgeschlagen' }
Get-Item (Join-Path $win 'Vortragsmanager.exe')
Compress-Archive -Path $win -DestinationPath (Join-Path $ziel "Vortragsmanager-$version-Windows-x64.zip")
```

**Test:** ZIP in einen neuen Ordner entpacken und darin `Windows-x64\Vortragsmanager.exe` starten. 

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

## 4. iOS – TestFlight-IPA für Sideloadly verwenden

Ein Build reicht für beide Installationswege. Codemagic lädt die signierte IPA automatisch zu App Store Connect hoch. Sideloadly signiert dieselbe Datei bei der Installation erneut.

1. Andernfalls starte den Workflow `ios-testflight` auf `main` wie im Abschnitt TestFlight beschrieben.
2. Prüfe die Commit-ID und lade unter **Artifacts** die Datei **Vortragsmanager.ipa** herunter.
3. Kopiere die Datei in den Versionsordner aus Schritt 1.

   ```powershell
   Copy-Item "$HOME\Downloads\Vortragsmanager.ipa" (Join-Path $ziel 'Vortragsmanager.ipa')
   ```

### Auf dem iPhone oder iPad testen

1. Öffne [Sideloadly](https://sideloadly.io/), verbinde das entsperrte Gerät und wähle es aus.
2. Ziehe `Vortragsmanager.ipa` in Sideloadly, klicke auf **Start** und folge den Anmeldeschritten.
3. Vertraue bei Bedarf unter **Einstellungen → Allgemein → VPN und Geräteverwaltung** dem Entwicklerprofil. Ab iOS oder iPadOS 16 kannst du bei Bedarf unter **Datenschutz & Sicherheit** den Entwicklermodus aktivieren.
4. Starte die App. Wenn die Signatur abläuft, kannst du dieselbe IPA erneut signieren.

[Codemagic-Anleitung zum manuellen Build](https://docs.codemagic.io/getting-started/yaml/) · [Sideloadly-FAQ](https://sideloadly.io/faq.html)

## 5. Freigabe prüfen und Dateien bereitstellen

```powershell
$dateien = @(
    (Join-Path $ziel "Vortragsmanager-$version-Windows-x64.zip")
    (Join-Path $ziel "Vortragsmanager-$version-Android.apk")
    (Join-Path $ziel 'Vortragsmanager.ipa')
)
Get-Item -LiteralPath $dateien | Select-Object Name, Length
Get-FileHash -LiteralPath $dateien -Algorithm SHA256
```

Für die Weitergabe diese drei Dateien bereitstellen. Optional unter [GitHub Releases](https://github.com/thomasramm/Vortragsmanager2/releases) **Draft a new release** wählen, Tag wie `v2.0.1` am geprüften Commit anlegen, Änderungen aus dem Changelog übernehmen und die drei Dateien anhängen. Auf das Entpacken der Windows-ZIP und die Signierung der IPA hinweisen. Sichtbarkeit prüfen, dann **Publish release** wählen. 


# Testen


# Veröffentlichen
1. Changelog.md aktualisieren
2. .\Vortragsmanager\Vortragsmanager.csproj bearbeiten und mindestens Versionsnummer XX hochzählen (Zeile 37)
   <ApplicationDisplayVersion>2.0.XX</ApplicationDisplayVersion>

## Microsoft
3. Programm für Windows kompilieren und MSIX Paket erstellen
   -> Microsoft-Store-Paket.ps1
   -> Paket liegt in .\Vortragsmanager\AppPackages\


4. https://partner.microsoft.com -> Apps -> Apps und Spiele -> Vortragsmanager DeLuxe 2
   -> Update starten
   -> Pakete -> neues Bundle hochladen
   -> Store-Einträge -> Deutsch -> Neuigkeiten in dieser Version
      Inhalte der Changelog hier eintragen
   -> Zur Zertifizierung übermitteln

## Apple
1. Neue Vortragsmanager-Version commiten und mit Github Synchronisieren
2. [codemagic.io] -> Vortragsmanager -> Start new Build
	branch = main
	workflow = Vortragsmanager Apple Testflight
   -> die neue Version steht automatisch in TestFlight zur Verfügung
   -> die neue Version wird im AppStore Connect hochgeladen, aber noch nicht freigegeben.
   -> im Log von Publishing ca. 20 Zeilen hochscroppen, dort sieht man die erzeugte Versionsnummer
      > Version code: 14
      > Version: 2.0.0
   -> beide Artefakte herunterladen und umbenennen in Vortragsmanager-[Version].[VersionCode].*
     -> Zum Testen: ipa Datei per Sideloadly auf iPad oder iPhone kopieren

3. [https://appstoreconnect.apple.com/apps/] -> Vertrieb
   -> iOS-App -> Build, neues Build auswählen (auf korrekten Version Code achten!)


## Android
	

