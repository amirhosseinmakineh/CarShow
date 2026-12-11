WITH Deduplicated AS
(
    SELECT
        Id,
        Metadata,
        ROW_NUMBER() OVER
        (
            PARTITION BY ChannelUsername, TelegramMessageId
            ORDER BY CollectedAt DESC, Id DESC
        ) AS RowNum
    FROM dbo.TelegramRawArchiveSnapshots
    WHERE ISJSON(Metadata) = 1
),
Archive AS
(
    SELECT
        A.Id,
        V.Model,
        V.Trim,
        V.Year,
        V.Price,
        V.IsSale,
        M.OriginalText
    FROM Deduplicated A
    CROSS APPLY OPENJSON(A.Metadata)
    WITH
    (
        Version INT,
        OriginalText NVARCHAR(MAX)
    ) M
    CROSS APPLY OPENJSON(A.Metadata, '$.Vehicles')
    WITH
    (
        Model NVARCHAR(200),
        Trim NVARCHAR(200),
        Year NVARCHAR(10),
        Price NVARCHAR(100),
        IsSale BIT
    ) V
    WHERE A.RowNum = 1
      AND M.Version = 2
),
UniqueAds AS
(
    SELECT DISTINCT
        Model,
        Trim,
        Year,
        Price,
        IsSale,
        OriginalText
    FROM Archive
),
Normalized AS
(
    SELECT
        TRIM(Model) AS Model,
        ISNULL(TRIM(Trim), N'') AS Trim,
        TRANSLATE(
            TRIM(Year),
            N'۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩',
            N'01234567890123456789'
        ) AS RawYear,
        TRANSLATE(
            TRIM(Price),
            N'۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩',
            N'01234567890123456789'
        ) AS RawPrice
    FROM UniqueAds
    WHERE IsSale = 1
      AND ISNULL(TRIM(Model), N'') <> N''
),
PriceParts AS
(
    SELECT
        *,
        TRIM(Model) AS Model,
        ISNULL(TRIM(Trim), N'') AS Trim,
    WHERE IsSale = 1
      AND ISNULL(TRIM(Model), N'') <> N''
),
PriceParts AS
(
    SELECT
        *,
        TRIM(Model) AS Model,
        ISNULL(TRIM(Trim), N'') AS Trim,

