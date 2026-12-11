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
        CASE
            WHEN LEN(N.ModelName) % 2 = 1
                AND LEFT(N.ModelName, LEN(N.ModelName) / 2) = RIGHT(N.ModelName, LEN(N.ModelName) / 2)
                AND SUBSTRING(N.ModelName, LEN(N.ModelName) / 2 + 1, 1) = N' '
            THEN LEFT(N.ModelName, LEN(N.ModelName) / 2)
            ELSE N.ModelName
        END AS Model,
        TRIM(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
            N' ' + N.TrimName + N' ',
            N' با رینگ ', N' '),
            N' پانا ', N' پانوراما '),
            N' اتومات ', N' اتوماتیک '),
            N' دستی ', N' دنده '),
            N' دنده ای ', N' دنده '),
            N'  ', N' '),
            N'  ', N' ')) AS Trim,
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
    CROSS APPLY
    (
        SELECT
            TRIM(REPLACE(REPLACE(REPLACE(REPLACE(LOWER(TRANSLATE(Model,
                N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789')),
                NCHAR(8204), N' '), NCHAR(9), N' '), N'  ', N' '), N'  ', N' ')) AS ModelName,
            TRIM(REPLACE(REPLACE(REPLACE(REPLACE(LOWER(TRANSLATE(ISNULL(Trim, N''),
                N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789')),
                NCHAR(8204), N' '), NCHAR(9), N' '), N'  ', N' '), N'  ', N' ')) AS TrimName
    ) N
    WHERE IsSale = 1
      AND ISNULL(TRIM(Model), N'') <> N''
),
PriceParts AS
(
    SELECT
        *,
        CASE
            WHEN RawPrice LIKE N'%میلیارد' THEN N'Billion'
            WHEN RawPrice LIKE N'%میلیون' THEN N'Million'
            ELSE N'Numeric'
        END AS PriceUnit,
        TRIM(
            REPLACE(REPLACE(RawPrice, N'میلیارد', N''), N'میلیون', N'')
        ) AS AmountText
    FROM Normalized
),
Converted AS
(
    SELECT
        Model,
        Trim,
        CASE
            WHEN TRY_CONVERT(INT, RawYear) BETWEEN 2000 AND 2099
                THEN TRY_CONVERT(INT, RawYear)
            WHEN TRY_CONVERT(INT, RawYear) BETWEEN 1300 AND 1499
                THEN TRY_CONVERT(INT, RawYear) + 621
            WHEN TRY_CONVERT(INT, RawYear) BETWEEN 400 AND 499
                THEN TRY_CONVERT(INT, RawYear) + 1621
            WHEN LEN(RawYear) = 2 AND RawYear LIKE '0[0-9]'
                THEN TRY_CONVERT(INT, RawYear) + 2021
            ELSE NULL
        END AS Year,
        CAST(
            CASE
                WHEN PriceUnit = N'Billion'
                    THEN TRY_CONVERT(
                        DECIMAL(19,9),
                        REPLACE(REPLACE(AmountText, '/', '.'), ',', '.')
                    )
                WHEN PriceUnit = N'Million'
                    THEN TRY_CONVERT(
                        DECIMAL(19,9),
                        REPLACE(REPLACE(AmountText, '/', '.'), ',', '.')
                    ) / 1000.0
                WHEN RawPrice COLLATE Latin1_General_100_BIN2
                    NOT LIKE '%[^0-9]%'
                    AND LEN(RawPrice) BETWEEN 4 AND 5
                    THEN TRY_CONVERT(DECIMAL(19,9), RawPrice) / 1000.0
                WHEN RawPrice COLLATE Latin1_General_100_BIN2
                    NOT LIKE '%[^0-9]%'
                    AND LEN(RawPrice) BETWEEN 6 AND 8
                    THEN TRY_CONVERT(DECIMAL(19,9), RawPrice) / 1000000.0
                ELSE NULL
            END
            AS DECIMAL(19,9)
        ) AS PriceBillion
    FROM PriceParts
),
Eligible AS
(
    SELECT *
    FROM Converted
    WHERE Year IS NOT NULL
      AND PriceBillion > 0
      AND PriceBillion < 1000
),
CanonicalCatalog AS
(
    SELECT DISTINCT TRIM(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(LOWER(TRANSLATE(ISNULL(CarName, N''), N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789')), NCHAR(8204), N' '), NCHAR(9), N' '), N'  ', N' '), N'  ', N' '), N'  ', N' '), NCHAR(13), N' '), NCHAR(10), N' '), N'  ', N' '), N'  ', N' ')) AS ModelKey,
        TRIM(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(N' ' + TRIM(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(LOWER(TRANSLATE(ISNULL(TrimName, N''), N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789')), NCHAR(8204), N' '), NCHAR(9), N' '), N'  ', N' '), N'  ', N' '), N'  ', N' '), NCHAR(13), N' '), NCHAR(10), N' '), N'  ', N' '), N'  ', N' ')) + N' ', N' با رینگ ', N' '), N' پانا ', N' پانوراما '), N' اتومات ', N' اتوماتیک '), N' دستی ', N' دنده '), N' دنده ای ', N' دنده '), N' صفر کیلومتر ', N' '), N' فوری ', N' '), N'  ', N' '), N'  ', N' ')) AS TrimKey,
        TRIM(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(LOWER(TRANSLATE(ISNULL(CompanyName, N''), N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789')), NCHAR(8204), N' '), NCHAR(9), N' '), N'  ', N' '), N'  ', N' '), N'  ', N' '), NCHAR(13), N' '), NCHAR(10), N' '), N'  ', N' '), N'  ', N' ')) AS CompanyKey
    FROM dbo.Catalog
    WHERE IsDelete = 0 AND TRIM(CarName) <> N'' AND TRIM(CompanyName) <> N''
),
Resolved AS
(
    SELECT E.*, M.ModelKey AS CanonicalModel, M.TrimKey AS CanonicalTrim,
        CASE WHEN M.MatchCount = 1 THEN 1 ELSE 0 END AS IdentityVerified
    FROM Eligible E
    OUTER APPLY
    (
        SELECT COUNT(*) AS MatchCount, MIN(B.ModelKey) AS ModelKey, MIN(B.TrimKey) AS TrimKey
        FROM
        (
            SELECT DISTINCT C.ModelKey, C.TrimKey, C.CompanyKey
            FROM CanonicalCatalog C
            WHERE (E.Model = C.ModelKey OR E.Model = CONCAT(C.CompanyKey, N' ', C.ModelKey))
              AND E.Trim = C.TrimKey
        ) B
    ) M
),
CanonicalEligible AS
(
    SELECT CASE WHEN IdentityVerified = 1 THEN CanonicalModel ELSE Model END AS Model,
        CASE WHEN IdentityVerified = 1 THEN CanonicalTrim ELSE Trim END AS Trim,
        Year, PriceBillion, IdentityVerified
    FROM Resolved
),
Ranked AS
(
    SELECT
        *,
        COUNT(*) OVER
        (
            PARTITION BY Model, Trim, Year, IdentityVerified
        ) AS TotalCount,
        ROW_NUMBER() OVER
        (
            PARTITION BY Model, Trim, Year, IdentityVerified
            ORDER BY PriceBillion
        ) AS PriceRank
    FROM CanonicalEligible
),
PriceStatistics AS
(
    SELECT
        Model,
        Trim,
        Year,
        IdentityVerified,
        MAX(TotalCount) AS TotalCount,
        MIN(PriceBillion) AS MinPrice,
        MAX(PriceBillion) AS MaxPrice,
        AVG(PriceBillion) AS AveragePrice,
        AVG(
            CASE
                WHEN PriceRank IN
                (
                    (TotalCount + 1) / 2,
                    (TotalCount + 2) / 2
                )
                THEN PriceBillion
            END
        ) AS MedianPrice
    FROM Ranked
    GROUP BY Model, Trim, Year, IdentityVerified
),
FinalResult AS
(
    SELECT
        *,
        CASE WHEN IdentityVerified = 0 THEN 'UnverifiedVehicleIdentity' WHEN MaxPrice >= MinPrice * 1.015 THEN 'PriceSpreadExceeded' ELSE 'Approved' END AS Status
    FROM PriceStatistics
),
CleanedModels AS
(
    SELECT *,
        CASE
            WHEN LEN(Model) % 2 = 1
                AND LEFT(Model, LEN(Model) / 2) = RIGHT(Model, LEN(Model) / 2)
                AND SUBSTRING(Model, LEN(Model) / 2 + 1, 1) = N' '
            THEN TRIM(LEFT(Model, LEN(Model) / 2))
            ELSE TRIM(Model)
        END AS CleanModel
    FROM FinalResult
),
CatalogCompanies AS
(
    SELECT
        LOWER(TRIM(REPLACE(TRANSLATE(CarName, N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789'), NCHAR(8204), N' '))) AS CarName,
        TRIM(CompanyName) AS CompanyName,
        MIN(TRIM(CarName)) AS CatalogModelName
    FROM dbo.Catalog
    WHERE IsDelete = 0
      AND ISNULL(TRIM(CarName), N'') <> N''
      AND ISNULL(TRIM(CompanyName), N'') <> N''
    GROUP BY LOWER(TRIM(REPLACE(TRANSLATE(CarName, N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789'), NCHAR(8204), N' '))),
        TRIM(CompanyName)
),
CatalogLookup AS
(
    SELECT CarName,
        STRING_AGG(CAST(CompanyName AS NVARCHAR(MAX)), N'، ') AS CompanyName,
        CASE WHEN COUNT(*) = 1 THEN MIN(CatalogModelName) END AS CatalogModelName
    FROM CatalogCompanies
    GROUP BY CarName
)
SELECT
    TRIM(CONCAT(F.CleanModel, N' ', F.Trim)) AS [نام خودرو],
    F.Trim AS [تیپ از آرشیو],
    F.Year - 621 AS [سال ساخت شمسی],
    F.Year AS [سال ساخت میلادی],
    C.CompanyName AS [شرکت],
    F.CleanModel AS Model,
    F.Trim,
    F.Year,
    F.Year - 621 AS PersianYear,
    F.TotalCount,
    F.TotalCount AS ValidCount,
    0 AS RemovedCount,
    CAST(F.MedianPrice AS DECIMAL(19,3)) AS MedianPriceBillion,
    CAST(F.MinPrice AS DECIMAL(19,3)) AS MinPriceBillion,
    CAST(F.MaxPrice AS DECIMAL(19,3)) AS MaxPriceBillion,
    CASE
        WHEN F.Status = 'Approved'
        THEN CAST(ROUND(F.AveragePrice, 3) AS DECIMAL(19,3))
    END AS ReferencePriceBillion,
    CASE
        WHEN F.Status = 'Approved'
        THEN CAST(ROUND(F.AveragePrice, 3) * 1000000000 AS BIGINT)
    END AS ReferencePriceToman,
    F.Status,
    Company.CompanyId,
    C.CompanyName,
    C.CatalogModelName
FROM CleanedModels F
CROSS APPLY
(
    SELECT LOWER(TRIM(REPLACE(TRANSLATE(F.CleanModel,
        N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789'), NCHAR(8204), N' '))) AS ModelKey,
        LOWER(TRIM(REPLACE(TRANSLATE(CONCAT(F.CleanModel, N' ', F.Trim),
        N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789'), NCHAR(8204), N' '))) AS FullKey
) K
OUTER APPLY
(
    SELECT CASE WHEN COUNT(DISTINCT B.CompanyName) = 1 THEN MIN(B.CompanyName) END AS CompanyName,
        CASE WHEN COUNT(*) = 1 THEN MIN(B.CatalogModelName) END AS CatalogModelName
    FROM
    (
        SELECT TOP (1) WITH TIES L.CompanyName, L.CatalogModelName
        FROM CatalogLookup L
        WHERE L.CarName = K.ModelKey
           OR (LEN(L.CarName) >= 2 AND CHARINDEX(N' ' + L.CarName + N' ', N' ' + K.FullKey + N' ') > 0)
        ORDER BY CASE WHEN L.CarName = K.ModelKey THEN 0 ELSE 1 END,
                 LEN(L.CarName) DESC
    ) B
) C
OUTER APPLY
(
    SELECT MIN(RegisteredCompany.Id) AS CompanyId
    FROM dbo.Companies AS RegisteredCompany
    WHERE RegisteredCompany.IsDelete = 0
      AND CHARINDEX(N'،', C.CompanyName) = 0
      AND LOWER(TRANSLATE(TRIM(RegisteredCompany.Name), N'يك', N'یک'))
        = LOWER(TRANSLATE(TRIM(C.CompanyName), N'يك', N'یک'))
) AS Company
ORDER BY F.TotalCount DESC, F.CleanModel, F.Trim, F.Year DESC;
