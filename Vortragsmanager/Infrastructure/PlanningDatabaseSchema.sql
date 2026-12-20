CREATE TABLE IF NOT EXISTS Parameter (
    Name TEXT,
    Wert TEXT);

CREATE TABLE IF NOT EXISTS Conregation (
    Id INTEGER,
    Kreis INTEGER,
    Name TEXT,
    Anschrift1 TEXT,
    Anschrift2 TEXT,
    Anreise TEXT,
    Entfernung INTEGER,
    Telefon TEXT,
    Koordinator TEXT,
    KoordinatorTelefon TEXT,
    KoordinatorMobil TEXT,
    KoordinatorMail TEXT,
    KoordinatorJw TEXT,
    Zoom TEXT,
    Aktualisierung DATETIME);

CREATE TABLE IF NOT EXISTS Conregation_Zusammenkunftszeiten (
    IdConregation INTEGER,
    Jahr INTEGER,
    Tag INTEGER,
    Zeit TEXT);

CREATE TABLE IF NOT EXISTS Invitation (
    IdAltester INTEGER,
    IdVortrag INTEGER,
    IdConregation INTEGER,
    Datum INTEGER,
    Status INTEGER,
    LetzteAktion TEXT,
    Kommentar TEXT,
    ErinnerungsmailGesendet INTEGER);

CREATE TABLE IF NOT EXISTS Events (
    Typ INTEGER,
    Name TEXT,
    Thema TEXT,
    VORTRAGENDER TEXT,
    Datum INTEGER,
    IdVortrag INTEGER);

CREATE TABLE IF NOT EXISTS Outside (
    IdSpeaker INTEGER,
    IdConregation INTEGER,
    Datum INTEGER,
    Reason INTEGER,
    IdTalk INTEGER);

CREATE TABLE IF NOT EXISTS Speaker (
    Id INTEGER,
    Name TEXT,
    IdConregation INTEGER,
    Mail TEXT,
    Telefon TEXT,
    Mobil TEXT,
    Altester INTEGER,
    Aktiv INTEGER,
    InfoPrivate TEXT,
    InfoPublic TEXT,
    Einladen INTEGER,
    JwMail TEXT,
    Abstand INTEGER,
    Foto BLOB);

CREATE TABLE IF NOT EXISTS Speaker_Vortrag (
    IdSpeaker INTEGER,
    IdTalk INTEGER,
    IdSong1 INTEGER,
    IdSong2 INTEGER);

CREATE TABLE IF NOT EXISTS Talks (
    Nummer INTEGER,
    Thema TEXT,
    Gultig INTEGER,
    ZuletztGehalten INTEGER);

CREATE TABLE IF NOT EXISTS Templates (
    Id INTEGER,
    Inhalt STRING);

CREATE TABLE IF NOT EXISTS Inquiry (
    Id INTEGER,
    IdConregation INTEGER,
    Status INTEGER,
    AnfrageDatum INTEGER,
    Kommentar STRING,
    Mailtext STRING);

CREATE TABLE IF NOT EXISTS Inquiry_Dates (
    IdInquiry INTEGER,
    Datum INTEGER);

CREATE TABLE IF NOT EXISTS Inquiry_SpeakerTalk (
    IdInquiry INTEGER,
    IdSpeaker INTEGER,
    IdTalk INTEGER);

CREATE TABLE IF NOT EXISTS Cancelation (
    Datum INTEGER,
    IdSpeaker INTEGER,
    IdLastStatus INTEGER);

CREATE TABLE IF NOT EXISTS Activity (
    Id INTEGER,
    Datum INTEGER,
    VersammlungId INTEGER,
    RednerId INTEGER,
    VortragId INTEGER,
    KalenderDatum INTEGER,
    Type INTEGER,
    Objekt TEXT,
    Kommentar TEXT,
    Mails TEXT);

CREATE TABLE IF NOT EXISTS Aufgaben (
    Id INTEGER,
    PersonName TEXT,
    IsVorsitz INTEGER,
    IsLeser INTEGER,
    SpeakerId INTEGER,
    Rating INTEGER);

CREATE TABLE IF NOT EXISTS Aufgaben_Kalender (
    Datum INTEGER,
    VorsitzId INTEGER,
    LeserId INTEGER);

CREATE TABLE IF NOT EXISTS Abwesenheiten (
    PersonId INTEGER,
    Datum INTEGER);
