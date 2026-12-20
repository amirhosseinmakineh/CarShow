SET NOCOUNT ON;
DROP TABLE IF EXISTS #IdentityCandidates, #ObservedTrims, #CatalogIdentityTrims, #Eligible, #Validation;
WITH Deduplicated AS
(
    SELECT
        Id, ChannelUsername, TelegramMessageId,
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
        A.Id, A.ChannelUsername, A.TelegramMessageId, TRY_CONVERT(int, J.[key]) AS VehicleIndex,
        V.Condition, V.Mileage, V.SaleStatus, V.Transmission, V.BlockEvidence,
        V.Model,
        V.Trim,
        V.Year,
        V.Price,
        V.IsSale,
        M.OriginalText,
        CASE WHEN N' ' + REPLACE(REPLACE(CONCAT(V.Model, N' ', V.Trim), NCHAR(8204), N' '), N'ي', N'ی') + N' ' NOT LIKE N'% حواله %'
      AND NOT ( (SELECT COUNT(*) FROM OPENJSON(A.Metadata, '$.Vehicles')) = 1
          AND ISNULL(M.OriginalText, N'') LIKE N'%حواله%') THEN 0 ELSE 1 END AS LegacyNonFullSale,
        CASE WHEN NOT ( (M.OriginalText IS NOT NULL) AND (SELECT COUNT(*) FROM OPENJSON(A.Metadata, '$.Vehicles')) = 1 AND EXISTS (
          SELECT 1 FROM (VALUES (TRANSLATE(REPLACE(REPLACE(REPLACE(M.OriginalText, NCHAR(8204), N' '), NCHAR(13), N' '), NCHAR(10), N' '), N'۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩يك', N'01234567890123456789یک'))) T(TextValue)
          WHERE T.TextValue LIKE N'%[1-9][0-9] هزار کیلومتر%'
             OR T.TextValue LIKE N'%[1-9] هزار کیلومتر%'
             OR T.TextValue LIKE N'%[1-9][0-9][0-9][0-9] کیلومتر%'
             OR T.TextValue LIKE N'%[1-9][0-9][0-9][0-9][0-9] کیلومتر%'
             OR T.TextValue LIKE N'%کارکرد%[1-9] هزار%'
             OR T.TextValue LIKE N'%کارکرد%[1-9][0-9] هزار%'
      )) THEN 0 ELSE 1 END AS LegacyUsed
    FROM Deduplicated A
    CROSS APPLY OPENJSON(A.Metadata)
    WITH
    (
        Version INT,
        OriginalText NVARCHAR(MAX)
    ) M
    CROSS APPLY OPENJSON(A.Metadata, '$.Vehicles') J
    CROSS APPLY OPENJSON(J.value)
    WITH
    (
        Model NVARCHAR(200),
        Trim NVARCHAR(200),
        Year NVARCHAR(10),
        Price NVARCHAR(100),
        IsSale BIT, Condition NVARCHAR(30), Mileage INT, SaleStatus NVARCHAR(30), Transmission NVARCHAR(30), BlockEvidence NVARCHAR(MAX)
    ) V
    WHERE A.RowNum = 1
      AND M.Version = 2
),
Normalized AS
(
    SELECT
        Id, ChannelUsername, TelegramMessageId, VehicleIndex, Condition, Mileage, SaleStatus, Transmission, BlockEvidence, OriginalText, IsSale, LegacyNonFullSale, LegacyUsed,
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
    FROM Archive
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
        Id, ChannelUsername, TelegramMessageId, VehicleIndex, Condition, Mileage, SaleStatus, Transmission, BlockEvidence, OriginalText, IsSale, LegacyNonFullSale, LegacyUsed, RawYear, RawPrice,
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
)
SELECT *, CAST(CASE
    WHEN ISNULL(IsSale,0) = 0 OR LegacyNonFullSale = 1 OR SaleStatus IN ('Sold','NonFullSale','Wanted') THEN 'NotAvailable'
    WHEN Condition = 'Used' OR Mileage > 0 OR LegacyUsed = 1 THEN 'UsedVehicle'
    WHEN ISNULL(Condition,'Unknown') <> 'Zero' THEN 'UnknownCondition'
    WHEN ISNULL(Model,'') = '' OR (Model IN (N'207',N'پژو 207') AND ISNULL(Transmission,'Unknown') = 'Unknown') THEN 'UnknownIdentity'
    WHEN PriceBillion IS NULL OR PriceBillion <= 0 OR PriceBillion >= 1000 THEN 'InvalidPrice'
    WHEN Year IS NULL OR Year > YEAR(SYSUTCDATETIME()) + 1 THEN 'InvalidYear'
    ELSE 'Eligible' END AS varchar(40)) AS Reason
INTO #Validation FROM Converted;

WITH Duplicates AS (
    SELECT Reason, ROW_NUMBER() OVER (PARTITION BY Model, Trim, Year, PriceBillion,
        COALESCE(NULLIF(BlockEvidence,N''),OriginalText) ORDER BY Id, VehicleIndex) AS DuplicateRank
    FROM #Validation WHERE Reason = 'Eligible'
)
UPDATE Duplicates SET Reason = 'DuplicateAdvertisement' WHERE DuplicateRank > 1;

SELECT CAST(Model AS NVARCHAR(200)) COLLATE DATABASE_DEFAULT AS Model,
    CAST(Trim AS NVARCHAR(200)) COLLATE DATABASE_DEFAULT AS Trim, Year, PriceBillion INTO #Eligible
FROM #Validation WHERE Reason = 'Eligible';
CREATE INDEX IX_Eligible ON #Eligible(Model, Year, Trim) INCLUDE (PriceBillion);

SELECT DISTINCT CAST(N.ModelKey AS NVARCHAR(400)) COLLATE DATABASE_DEFAULT AS ModelKey,
        CAST(N.TrimKey AS NVARCHAR(400)) COLLATE DATABASE_DEFAULT AS TrimKey
    INTO #CatalogIdentityTrims
    FROM dbo.Catalog C
    CROSS APPLY
    (
        SELECT
            TRIM(REPLACE(REPLACE(REPLACE(LOWER(TRANSLATE(C.CarName,
                N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789')),
                NCHAR(8204), N' '), N'  ', N' '), N'  ', N' ')) AS ModelKey,
            TRIM(REPLACE(REPLACE(REPLACE(LOWER(TRANSLATE(C.TrimName,
                N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789')),
                NCHAR(8204), N' '), N'  ', N' '), N'  ', N' ')) AS TrimKey
    ) N
    WHERE C.IsDelete = 0 AND N.ModelKey <> N'' AND N.TrimKey <> N'';
CREATE INDEX IX_CatalogIdentity ON #CatalogIdentityTrims(ModelKey, TrimKey);

SELECT Model, Trim, Year, COUNT(*) AS Samples,
    MIN(PriceBillion) AS MinPrice, MAX(PriceBillion) AS MaxPrice
INTO #ObservedTrims FROM #Eligible GROUP BY Model, Trim, Year;
CREATE INDEX IX_Observed ON #ObservedTrims(Model, Year, Trim);

SELECT ModelKey, TrimKey INTO #IdentityCandidates FROM #CatalogIdentityTrims
UNION
SELECT Model, Trim FROM #ObservedTrims
WHERE Samples >= 3 AND MaxPrice < MinPrice * 1.015;
CREATE INDEX IX_Candidates ON #IdentityCandidates(ModelKey, TrimKey);

WITH IdentityResolved AS
(
    SELECT E.Model,
        COALESCE(Match.TrimKey, E.Trim) AS Trim,
        E.Year, E.PriceBillion
    FROM #Eligible E
    OUTER APPLY
    (
        SELECT CASE WHEN COUNT(*) = 1 THEN MIN(T.TrimKey) END AS TrimKey
        FROM #IdentityCandidates T
        WHERE T.ModelKey = E.Model
          AND LEFT(E.Trim, LEN(T.TrimKey) + 1) = T.TrimKey + N' '
          AND LEN(T.TrimKey) - LEN(REPLACE(T.TrimKey, N' ', N'')) >= 1
          AND NOT EXISTS
          (
              SELECT 1 FROM #IdentityCandidates X
              WHERE X.ModelKey = E.Model AND X.TrimKey <> T.TrimKey
                AND (X.TrimKey = E.Trim OR LEFT(X.TrimKey, LEN(T.TrimKey) + 1) = T.TrimKey + N' ')
          )
          AND
          (
              EXISTS (SELECT 1 FROM #CatalogIdentityTrims C
                      WHERE C.ModelKey = T.ModelKey AND C.TrimKey = T.TrimKey)
              OR EXISTS
              (
                  SELECT 1 FROM #ObservedTrims B
                  WHERE B.Model = E.Model AND B.Year = E.Year AND B.Trim = T.TrimKey
                    AND B.Samples >= 3
                    AND E.PriceBillion < B.MinPrice * 1.015
                    AND B.MaxPrice < E.PriceBillion * 1.015
              )
          )
    ) Match
),
Ranked AS
(
    SELECT
        *,
        COUNT(*) OVER
        (
            PARTITION BY Model, Trim, Year
        ) AS TotalCount,
        ROW_NUMBER() OVER
        (
            PARTITION BY Model, Trim, Year
            ORDER BY PriceBillion
        ) AS PriceRank
    FROM IdentityResolved
),
PriceStatistics AS
(
    SELECT
        Model,
        Trim,
        Year,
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
    GROUP BY Model, Trim, Year
),
FinalResult AS
(
    SELECT
        *,
        CASE WHEN MaxPrice >= MinPrice * 1.015 THEN 'PriceSpreadExceeded' ELSE 'Approved' END AS Status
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
ORDER BY F.TotalCount DESC, F.CleanModel, F.Trim, F.Year DESC;        CASE WHEN  THEN 0 ELSE 1 END AS LegacyNonFullSale,
        CASE WHEN  THEN 0 ELSE 1 END AS LegacyUsed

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
)
SELECT CAST(Model AS NVARCHAR(200)) COLLATE DATABASE_DEFAULT AS Model,
    CAST(Trim AS NVARCHAR(200)) COLLATE DATABASE_DEFAULT AS Trim, Year, PriceBillion INTO #Eligible
FROM Converted WHERE Year IS NOT NULL AND PriceBillion > 0 AND PriceBillion < 1000;
CREATE INDEX IX_Eligible ON #Eligible(Model, Year, Trim) INCLUDE (PriceBillion);

SELECT DISTINCT CAST(N.ModelKey AS NVARCHAR(400)) COLLATE DATABASE_DEFAULT AS ModelKey,
        CAST(N.TrimKey AS NVARCHAR(400)) COLLATE DATABASE_DEFAULT AS TrimKey
    INTO #CatalogIdentityTrims
    FROM dbo.Catalog C
    CROSS APPLY
    (
        SELECT
            TRIM(REPLACE(REPLACE(REPLACE(LOWER(TRANSLATE(C.CarName,
                N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789')),
                NCHAR(8204), N' '), N'  ', N' '), N'  ', N' ')) AS ModelKey,
            TRIM(REPLACE(REPLACE(REPLACE(LOWER(TRANSLATE(C.TrimName,
                N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789')),
                NCHAR(8204), N' '), N'  ', N' '), N'  ', N' ')) AS TrimKey
    ) N
    WHERE C.IsDelete = 0 AND N.ModelKey <> N'' AND N.TrimKey <> N'';
CREATE INDEX IX_CatalogIdentity ON #CatalogIdentityTrims(ModelKey, TrimKey);

SELECT Model, Trim, Year, COUNT(*) AS Samples,
    MIN(PriceBillion) AS MinPrice, MAX(PriceBillion) AS MaxPrice
INTO #ObservedTrims FROM #Eligible GROUP BY Model, Trim, Year;
CREATE INDEX IX_Observed ON #ObservedTrims(Model, Year, Trim);

SELECT ModelKey, TrimKey INTO #IdentityCandidates FROM #CatalogIdentityTrims
UNION
SELECT Model, Trim FROM #ObservedTrims
WHERE Samples >= 3 AND MaxPrice < MinPrice * 1.015;
CREATE INDEX IX_Candidates ON #IdentityCandidates(ModelKey, TrimKey);

WITH IdentityResolved AS
(
    SELECT E.Model,
        COALESCE(Match.TrimKey, E.Trim) AS Trim,
        E.Year, E.PriceBillion
    FROM #Eligible E
    OUTER APPLY
    (
        SELECT CASE WHEN COUNT(*) = 1 THEN MIN(T.TrimKey) END AS TrimKey
        FROM #IdentityCandidates T
        WHERE T.ModelKey = E.Model
          AND LEFT(E.Trim, LEN(T.TrimKey) + 1) = T.TrimKey + N' '
          AND LEN(T.TrimKey) - LEN(REPLACE(T.TrimKey, N' ', N'')) >= 1
          AND NOT EXISTS
          (
              SELECT 1 FROM #IdentityCandidates X
              WHERE X.ModelKey = E.Model AND X.TrimKey <> T.TrimKey
                AND (X.TrimKey = E.Trim OR LEFT(X.TrimKey, LEN(T.TrimKey) + 1) = T.TrimKey + N' ')
          )
          AND
          (
              EXISTS (SELECT 1 FROM #CatalogIdentityTrims C
                      WHERE C.ModelKey = T.ModelKey AND C.TrimKey = T.TrimKey)
              OR EXISTS
              (
                  SELECT 1 FROM #ObservedTrims B
                  WHERE B.Model = E.Model AND B.Year = E.Year AND B.Trim = T.TrimKey
                    AND B.Samples >= 3
                    AND E.PriceBillion < B.MinPrice * 1.015
                    AND B.MaxPrice < E.PriceBillion * 1.015
              )
          )
    ) Match
),
Ranked AS
(
    SELECT
        *,
        COUNT(*) OVER
        (
            PARTITION BY Model, Trim, Year
        ) AS TotalCount,
        ROW_NUMBER() OVER
        (
            PARTITION BY Model, Trim, Year
            ORDER BY PriceBillion
        ) AS PriceRank
    FROM IdentityResolved
),
PriceStatistics AS
(
    SELECT
        Model,
        Trim,
        Year,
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
    GROUP BY Model, Trim, Year
),
FinalResult AS
(
    SELECT
        *,
        CASE WHEN MaxPrice >= MinPrice * 1.015 THEN 'PriceSpreadExceeded' ELSE 'Approved' END AS Status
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

SELECT Id AS ArchiveId, ChannelUsername, TelegramMessageId, VehicleIndex, Model, Trim, RawYear, Year, RawPrice, PriceBillion, Condition, Mileage, SaleStatus, Transmission, Reason FROM #Validation ORDER BY Id, VehicleIndex;
