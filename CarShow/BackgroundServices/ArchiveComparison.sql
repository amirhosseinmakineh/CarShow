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
            WHEN N.ModelName IN (N'207', N'پژو 207')
              OR N.ModelName LIKE N'207 %' OR N.ModelName LIKE N'پژو 207 %' THEN N'207'
            ELSE N.ModelName
        END AS Model,
        TRIM(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
            N' ' + CASE WHEN Embedded.EmbeddedTrim = N'' THEN N.TrimName
                     WHEN N.TrimName IN (N'', Embedded.EmbeddedTrim) THEN Embedded.EmbeddedTrim
                     ELSE CONCAT(Embedded.EmbeddedTrim, N' ', N.TrimName) END + N' ',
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
    CROSS APPLY (SELECT CASE
        WHEN N.ModelName IN (N'207 207', N'پژو 207 پژو 207') THEN N''
        WHEN N.ModelName LIKE N'پژو 207 %' THEN TRIM(SUBSTRING(N.ModelName, 9, 200))
        WHEN N.ModelName LIKE N'207 %' THEN TRIM(SUBSTRING(N.ModelName, 5, 200))
        ELSE N'' END AS EmbeddedTrim) Embedded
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
SELECT C.*, F.*, CAST('Eligible' AS varchar(40)) AS Reason,
    CAST(0 AS bit) AS IsDuplicate
INTO #Validation
FROM Converted C
CROSS APPLY
(
    SELECT TRANSLATE(COALESCE(NULLIF(C.BlockEvidence,N''), C.OriginalText, N''),
        N'۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'01234567890123456789') AS EvidenceText
) E
CROSS APPLY
(
    SELECT REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
        E.EvidenceText, N'/', N''), N'.', N''), N',', N''),
        N'٬', N''), N'٫', N''), N' ', N''), NCHAR(8204), N'') AS EvidenceCompact
) P
CROSS APPLY
(
    SELECT CAST(CASE
        WHEN C.PriceBillion IS NULL OR C.PriceBillion <= 0 THEN 0
        WHEN (C.PriceBillion * 1000 = FLOOR(C.PriceBillion * 1000)
              AND CHARINDEX(CONVERT(NVARCHAR(30), TRY_CONVERT(BIGINT, C.PriceBillion * 1000)), P.EvidenceCompact) > 0)
          OR ((C.RawPrice LIKE N'%میلیارد' OR C.RawPrice LIKE N'%میلیون')
              AND CHARINDEX(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(C.RawPrice, N' ', N''), N'/', N''), N'.', N''), N',', N''), N'٬', N''),
                  P.EvidenceCompact) > 0)
        THEN 0 ELSE 1 END AS bit) AS PriceEvidenceMissing
) Proof
CROSS APPLY (SELECT
    CAST(CASE WHEN ISNULL(IsSale,0) = 0 OR LegacyNonFullSale = 1 OR SaleStatus IN ('Sold','NonFullSale','Wanted') THEN 1 ELSE 0 END AS bit) AS NotAvailable,
    CAST(CASE WHEN Condition = 'Used' OR Mileage > 0 OR LegacyUsed = 1 THEN 1 ELSE 0 END AS bit) AS IsUsed,
    CAST(CASE WHEN ISNULL(Condition,'Unknown') NOT IN ('Zero','Used') AND ISNULL(Mileage,0) <= 0 AND LegacyUsed = 0 THEN 1 ELSE 0 END AS bit) AS ConditionUnconfirmed,
    CAST(CASE WHEN ISNULL(Model,'') IN (N'',N'صفر',N'خودرو',N'ماشین',N'فروش',N'قیمت',N'کارکرده') OR (Model IN (N'207',N'پژو 207') AND ISNULL(Transmission,'Unknown') = 'Unknown') THEN 1 ELSE 0 END AS bit) AS InvalidIdentity,
    CAST(CASE WHEN PriceBillion IS NULL OR PriceBillion <= 0 OR PriceBillion >= 1000 OR Proof.PriceEvidenceMissing = 1 THEN 1 ELSE 0 END AS bit) AS InvalidPrice,
    Proof.PriceEvidenceMissing,
    CAST(CASE WHEN Year IS NULL OR Year > YEAR(SYSUTCDATETIME()) + 1 THEN 1 ELSE 0 END AS bit) AS InvalidYear
) F;

WITH Duplicates AS (
    SELECT IsDuplicate, ROW_NUMBER() OVER (PARTITION BY Model, Trim, Year, PriceBillion,
        COALESCE(NULLIF(BlockEvidence,N''),OriginalText) ORDER BY NotAvailable, IsUsed, InvalidIdentity, InvalidPrice, InvalidYear, ConditionUnconfirmed, Id, VehicleIndex) AS DuplicateRank
    FROM #Validation WHERE NULLIF(TRIM(COALESCE(NULLIF(BlockEvidence,N''),OriginalText)),N'') IS NOT NULL
)
UPDATE Duplicates SET IsDuplicate = 1 WHERE DuplicateRank > 1;

UPDATE #Validation SET Reason = CASE
    WHEN NotAvailable = 1 THEN 'NotAvailable'
    WHEN InvalidIdentity = 1 THEN 'UnknownIdentity'
    WHEN InvalidPrice = 1 THEN 'InvalidPrice'
    WHEN InvalidYear = 1 THEN 'InvalidYear'
    WHEN IsDuplicate = 1 THEN 'DuplicateAdvertisement'
    ELSE 'Eligible' END;

-- Keep proven gearbox evidence in the identity before aggregation. An unknown
-- gearbox is never inferred from a trim code (e.g. V4). Never mix manual
-- and automatic advertisements in the same price reference.
SELECT CAST(Model AS NVARCHAR(200)) COLLATE DATABASE_DEFAULT AS Model,
    CAST(TRIM(CASE
        WHEN Transmission = 'Automatic'
            AND (LOWER(COALESCE(NULLIF(BlockEvidence, N''), N'')) LIKE N'%اتومات%'
                 OR LOWER(COALESCE(NULLIF(BlockEvidence, N''), N'')) LIKE N'%cvt%'
                 OR LOWER(COALESCE(NULLIF(BlockEvidence, N''), N'')) LIKE N'%dct%')
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% اتومات%'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% اتو %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% cvt %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% dct %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% دنده%'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% دستی %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% mt %'
            THEN CONCAT(Trim, N' اتوماتیک')
        WHEN Transmission = 'Manual'
            AND (LOWER(COALESCE(NULLIF(BlockEvidence, N''), N'')) LIKE N'%دنده%'
                 OR LOWER(COALESCE(NULLIF(BlockEvidence, N''), N'')) LIKE N'%دستی%'
                 OR LOWER(COALESCE(NULLIF(BlockEvidence, N''), N'')) LIKE N'%mt%')
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% دنده%'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% دستی %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% mt %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% اتومات%'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% اتو %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% cvt %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% dct %'
            THEN CONCAT(Trim, N' دنده')
        ELSE Trim END) AS NVARCHAR(200)) COLLATE DATABASE_DEFAULT AS Trim,
    Year, PriceBillion, ChannelUsername INTO #Eligible
FROM #Validation WHERE Reason = 'Eligible';
CREATE INDEX IX_Eligible ON #Eligible(Model, Year, Trim) INCLUDE (PriceBillion);

SELECT DISTINCT CAST(CASE WHEN N.ModelKey IN (N'207',N'پژو 207') THEN N'207' ELSE N.ModelKey END AS NVARCHAR(400)) COLLATE DATABASE_DEFAULT AS ModelKey,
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
        E.Year, E.PriceBillion, E.ChannelUsername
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
        COUNT(DISTINCT NULLIF(TRIM(ChannelUsername), N'')) AS IndependentSourceCount,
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
-- A singleton is still eligible under the existing business rule. A
-- conservative review gate stops gross outliers only when at least two
-- OTHER same-model/same-year internally consistent trim groups corroborate
-- the price range. We never use other model years or cross-model prices.
PeerRanges AS
(
    SELECT F.*, P.PeerGroupCount, P.PeerMinPrice, P.PeerMaxPrice
    FROM PriceStatistics F
    OUTER APPLY
    (
        SELECT COUNT(*) AS PeerGroupCount,
            MIN(X.AveragePrice) AS PeerMinPrice, MAX(X.AveragePrice) AS PeerMaxPrice
        FROM PriceStatistics X
        WHERE X.Model = F.Model AND X.Year = F.Year AND X.Trim <> F.Trim
          AND X.MaxPrice < X.MinPrice * 1.015
    ) P
),
FinalResult AS
(
    SELECT *,
        CASE WHEN MaxPrice >= MinPrice * 1.015 THEN 'PriceSpreadExceeded'
             WHEN TotalCount = 1 AND PeerGroupCount >= 2
              AND (AveragePrice >= PeerMaxPrice * 2 OR AveragePrice * 2 <= PeerMinPrice)
                 THEN 'SuspiciousSingleSample'
             ELSE 'Approved' END AS Status
    FROM PeerRanges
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
CatalogNormalized AS
(
    SELECT CASE WHEN K.ModelKey IN (N'207',N'پژو 207') THEN N'207' ELSE K.ModelKey END AS CarName,
        K.TrimKey, TRIM(C.CompanyName) AS CompanyName, TRIM(C.CarName) AS CatalogModelName
    FROM dbo.Catalog C
    CROSS APPLY (SELECT
        LOWER(TRIM(REPLACE(TRANSLATE(C.CarName, N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789'), NCHAR(8204), N' '))) AS ModelKey,
        LOWER(TRIM(REPLACE(TRANSLATE(ISNULL(C.TrimName,N''), N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789'), NCHAR(8204), N' '))) AS TrimKey) K
    WHERE C.IsDelete = 0 AND K.ModelKey <> N'' AND ISNULL(TRIM(C.CompanyName), N'') <> N''
),
CatalogCompanies AS
(
    SELECT CarName, CompanyName, MIN(CatalogModelName) AS CatalogModelName
    FROM CatalogNormalized GROUP BY CarName, CompanyName
),
CatalogLookup AS
(
    SELECT CarName,
        STRING_AGG(CAST(CompanyName AS NVARCHAR(MAX)), N'، ') AS CompanyName,
        MIN(CatalogModelName) AS CatalogModelName
    FROM CatalogCompanies GROUP BY CarName
)
SELECT
    TRIM(CONCAT(F.CleanModel, N' ', F.Trim)) AS [نام خودرو],
    F.Trim AS [تیپ از آرشیو],
    F.Year - 621 AS [سال ساخت شمسی],
    F.Year AS [سال ساخت میلادی],
    Resolved.CompanyName AS [شرکت],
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
    Resolved.CompanyName AS CompanyName,
    C.CatalogModelName,
    F.IndependentSourceCount,
    F.PeerGroupCount,
    CAST(F.PeerMinPrice AS DECIMAL(19,3)) AS PeerMinPriceBillion,
    CAST(F.PeerMaxPrice AS DECIMAL(19,3)) AS PeerMaxPriceBillion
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
        CASE WHEN COUNT(*) = 1 THEN MIN(B.CatalogModelName) END AS CatalogModelName,
        CASE WHEN COUNT(*) = 1 THEN MIN(B.CarName) END AS CatalogKey
    FROM
    (
        SELECT TOP (1) WITH TIES L.CarName, L.CompanyName, L.CatalogModelName
        FROM CatalogLookup L
        WHERE L.CarName = K.ModelKey
           OR REPLACE(L.CarName,N' ',N'') = REPLACE(K.ModelKey,N' ',N'')
           OR (LEN(L.CarName) >= 2 AND CHARINDEX(N' ' + L.CarName + N' ', N' ' + K.FullKey + N' ') > 0)
        ORDER BY CASE WHEN L.CarName = K.ModelKey THEN 0
                      WHEN REPLACE(L.CarName,N' ',N'') = REPLACE(K.ModelKey,N' ',N'') THEN 1 ELSE 2 END,
                 CASE WHEN REPLACE(L.CarName,N' ',N'') = REPLACE(K.ModelKey,N' ',N'') THEN 0 ELSE LEN(L.CarName) END DESC
    ) B
) C
OUTER APPLY
(
    -- A shared model can belong to multiple importers; only a unique exact
    -- catalog trim may resolve the company. Never pick an arbitrary importer.
    SELECT CASE WHEN COUNT(DISTINCT CN.CompanyName) = 1 THEN MIN(CN.CompanyName) END AS CompanyName
    FROM CatalogNormalized CN
    WHERE CN.CarName = C.CatalogKey AND CN.TrimKey <> N''
      AND CN.TrimKey = F.Trim
) TrimCompany
CROSS APPLY (SELECT COALESCE(TrimCompany.CompanyName, C.CompanyName) AS CompanyName) Resolved
OUTER APPLY
(
    SELECT MIN(RegisteredCompany.Id) AS CompanyId
    FROM dbo.Companies AS RegisteredCompany
    WHERE RegisteredCompany.IsDelete = 0
      AND CHARINDEX(N'،', Resolved.CompanyName) = 0
      AND LOWER(TRANSLATE(TRIM(RegisteredCompany.Name), N'يك', N'یک'))
        = LOWER(TRANSLATE(TRIM(Resolved.CompanyName), N'يك', N'یک'))
) AS Company
ORDER BY F.TotalCount DESC, F.CleanModel, F.Trim, F.Year DESC;

SELECT Id AS ArchiveId, ChannelUsername, TelegramMessageId, VehicleIndex, Model, Trim, RawYear, Year, RawPrice, PriceBillion, Condition, Mileage, SaleStatus, Transmission, Reason, NotAvailable, IsUsed, ConditionUnconfirmed, InvalidIdentity, InvalidPrice, PriceEvidenceMissing, InvalidYear, IsDuplicate FROM #Validation ORDER BY Id, VehicleIndex;
