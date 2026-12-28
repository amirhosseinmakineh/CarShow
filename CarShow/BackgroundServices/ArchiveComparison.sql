SET NOCOUNT ON;
DROP TABLE IF EXISTS #IdentityCandidates, #ObservedTrims, #CatalogIdentityTrims, #Eligible, #Validation,
    #CatalogModelAliases, #CatalogDisplayRows, #CatalogDisplayCompanies, #CatalogModelForms, #CatalogCompanyForms;
DECLARE @ComparisonNow datetimeoffset = SYSUTCDATETIME();
DECLARE @MaxUsedMileageDifference int = 10000;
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
      AND PublishedAt >= DATEADD(hour, -24, @ComparisonNow)
      AND PublishedAt <= @ComparisonNow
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
        (SELECT COUNT(*) FROM OPENJSON(A.Metadata, '$.Vehicles')) AS VehicleCount,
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
        Id, ChannelUsername, TelegramMessageId, VehicleIndex, Condition, Mileage, SaleStatus, Transmission, BlockEvidence, OriginalText, VehicleCount, IsSale, LegacyNonFullSale, LegacyUsed,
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
        Id, ChannelUsername, TelegramMessageId, VehicleIndex, Condition, Mileage, SaleStatus, Transmission, BlockEvidence, OriginalText, VehicleCount, IsSale, LegacyNonFullSale, LegacyUsed, RawYear, RawPrice,
        Model,
        Trim,
        CASE
            WHEN TRY_CONVERT(INT, RawYear) BETWEEN 1980 AND 2099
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
                    AND LEN(RawPrice) BETWEEN 3 AND 5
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
    SELECT TRANSLATE(REPLACE(COALESCE(NULLIF(TRIM(C.BlockEvidence),N''),
        CASE WHEN C.VehicleCount = 1 THEN C.OriginalText END, N''), N'\n', NCHAR(10)),
        N'۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'01234567890123456789') AS EvidenceText
) E
CROSS APPLY
(
    SELECT CAST(CASE
        WHEN C.PriceBillion IS NULL OR C.PriceBillion <= 0 THEN 0
        WHEN EXISTS (
            SELECT 1 FROM STRING_SPLIT(REPLACE(E.EvidenceText,NCHAR(13),N''),NCHAR(10)) L
            -- Strip only reviewed presentation markers and known price/delivery prefixes.
            -- We still require equality of the complete price token, not a substring.
            CROSS APPLY (SELECT TRIM(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
                L.value COLLATE Latin1_General_100_BIN2, N'🔥', N''), N'💵', N''), N'💰', N''), N'✅', N''), N'🚨', N''), N'📞', N''), N'☎', N''), NCHAR(65039), N''), NCHAR(9), N' ')) AS LineText) S
            CROSS APPLY (SELECT CASE WHEN CHARINDEX(N'قیمت', S.LineText)>0 AND S.LineText NOT LIKE N'%خوش قیمت%'
                THEN CHARINDEX(N'قیمت', S.LineText) + 4
                WHEN S.LineText LIKE N'مبلغ %' OR S.LineText LIKE N'مبلغ:%' THEN 5
                WHEN S.LineText LIKE N'نرخ %' OR S.LineText LIKE N'نرخ:%' THEN 4
                ELSE 0 END AS LabelEnd) Q
            CROSS APPLY (SELECT TRIM(CASE WHEN Q.LabelEnd > 0
                THEN SUBSTRING(S.LineText,Q.LabelEnd,LEN(S.LineText))
                WHEN S.LineText LIKE N'قابل تحویل %' THEN SUBSTRING(S.LineText,LEN(N'قابل تحویل ')+1,LEN(S.LineText))
                WHEN S.LineText LIKE N'تحویل فوری %' THEN SUBSTRING(S.LineText,LEN(N'تحویل فوری ')+1,LEN(S.LineText))
                ELSE S.LineText END) AS AmountLine) A
            CROSS APPLY (SELECT TRIM(REPLACE(REPLACE(A.AmountLine,N':',N''),N'：',N'')) AS AmountText) B
            CROSS APPLY (SELECT CASE WHEN B.AmountText LIKE N'%تومان' THEN N'Toman'
                WHEN B.AmountText LIKE N'%تومن' THEN N'Toman'
                WHEN B.AmountText LIKE N'%میلیون' THEN N'Million'
                WHEN B.AmountText LIKE N'%میلیارد' THEN N'Billion' ELSE N'None' END AS EvidenceUnit,
                TRIM(REPLACE(REPLACE(REPLACE(REPLACE(B.AmountText, N'تومان',N''), N'تومن',N''), N'میلیارد',N''), N'میلیون',N'')) AS NumericText) U
            CROSS APPLY (SELECT REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
                B.AmountText,N'/',N''),N'.',N''),N',',N''),N'٬',N''),N'٫',N''),N' ',N''),NCHAR(8204),N'') AS Compact,
                REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
                U.NumericText,N'/',N''),N'.',N''),N',',N''),N'٬',N''),N'٫',N''),N' ',N''),NCHAR(8204),N'') AS NumericCompact) P
            WHERE TRIM(L.value) COLLATE Latin1_General_100_BIN2 NOT LIKE N'📞%' AND TRIM(L.value) COLLATE Latin1_General_100_BIN2 NOT LIKE N'☎%'
                AND P.NumericCompact <> N'' AND P.NumericCompact COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^0-9]%'
                AND (
                    (U.EvidenceUnit IN (N'None',N'Million',N'Toman') AND C.PriceBillion * 1000 = FLOOR(C.PriceBillion * 1000)
                      AND P.NumericCompact = CONVERT(NVARCHAR(30),TRY_CONVERT(BIGINT,C.PriceBillion * 1000))
                      AND (LEN(P.NumericCompact) >= 4 OR Q.LabelEnd > 0 OR U.EvidenceUnit <> N'None')
                      AND (U.NumericText = P.NumericCompact OR
                           (U.EvidenceUnit = N'None' AND TRY_CONVERT(DECIMAL(19,9),REPLACE(REPLACE(REPLACE(REPLACE(U.NumericText,N'/',N'.'),N',',N'.'),N'٬',N'.'),N'٫',N'.')) = C.PriceBillion)))
                    OR (U.EvidenceUnit = N'None' AND LEN(P.NumericCompact) BETWEEN 6 AND 8
                      AND C.PriceBillion * 1000000 = FLOOR(C.PriceBillion * 1000000)
                      AND P.NumericCompact = CONVERT(NVARCHAR(30),TRY_CONVERT(BIGINT,C.PriceBillion * 1000000)))
                    OR (U.EvidenceUnit IN (N'None',N'Toman') AND (Q.LabelEnd > 0 OR U.EvidenceUnit = N'Toman')
                      AND C.PriceBillion * 1000000000 = FLOOR(C.PriceBillion * 1000000000)
                      AND P.NumericCompact = CONVERT(NVARCHAR(30),TRY_CONVERT(BIGINT,C.PriceBillion * 1000000000)))
                    OR (U.EvidenceUnit IN (N'Billion',N'Toman')
                      AND TRY_CONVERT(DECIMAL(19,9),REPLACE(REPLACE(REPLACE(U.NumericText,N'/',N'.'),N',',N'.'),N'٫',N'.')) = C.PriceBillion)
                )
            AND (Q.LabelEnd > 0 OR U.EvidenceUnit <> N'None' OR
                (B.AmountText <> COALESCE(C.RawYear,N'') AND B.AmountText <> COALESCE(CONVERT(NVARCHAR(10),C.Year),N'')
                 AND B.AmountText <> COALESCE(CONVERT(NVARCHAR(10),C.Year - 621),N'')))
        ) THEN 0 ELSE 1 END AS bit) AS PriceEvidenceMissing
) Proof
CROSS APPLY (SELECT
    CAST(CASE WHEN ISNULL(IsSale,0) = 0 OR LegacyNonFullSale = 1 OR SaleStatus IN ('Sold','NonFullSale','Wanted') THEN 1 ELSE 0 END AS bit) AS NotAvailable,
    CAST(CASE WHEN Condition = 'Used' OR Mileage > 0 OR LegacyUsed = 1 THEN 1 ELSE 0 END AS bit) AS IsUsed,
    CAST(CASE WHEN ISNULL(Condition,'Unknown') NOT IN ('Zero','Used') AND (Mileage IS NULL OR Mileage < 0) AND LegacyUsed = 0 THEN 1 ELSE 0 END AS bit) AS ConditionUnconfirmed,
    CAST(CASE WHEN ISNULL(Model,'') IN (N'',N'صفر',N'خودرو',N'ماشین',N'فروش',N'قیمت',N'کارکرده') OR (Model IN (N'207',N'پژو 207') AND ISNULL(Transmission,'Unknown') = 'Unknown') THEN 1 ELSE 0 END AS bit) AS InvalidIdentity,
    CAST(CASE WHEN PriceBillion IS NULL OR PriceBillion <= 0 OR PriceBillion >= 1000 OR Proof.PriceEvidenceMissing = 1 THEN 1 ELSE 0 END AS bit) AS InvalidPrice,
    Proof.PriceEvidenceMissing,
    CAST(CASE WHEN Year IS NULL OR Year > YEAR(SYSUTCDATETIME()) + 1 THEN 1 ELSE 0 END AS bit) AS InvalidYear
) F;

-- Color words in historical archive identity labels are paint, not trim or model.
-- Preserve the raw per-vehicle BlockEvidence independently for paint extraction.
UPDATE V SET Model = Paintless.Model, Trim = Paintless.Trim
FROM #Validation V
CROSS APPLY (SELECT
    TRIM(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(N' ' + COALESCE(V.Model, N'') + N' ', N' سفید صدفی ', N' '), N' نوک مدادی ', N' '), N' نقره ای ', N' '), N' نقره‌ای ', N' '), N' قهوه ای ', N' '), N' قهوه‌ای ', N' '), N' سرمه ای ', N' '), N' سرمه‌ای ', N' '), N' سفید ', N' '), N' مشکی ', N' '), N' سیاه ', N' '), N' طوسی ', N' '), N' خاکستری ', N' '), N' بادمجانی ', N' '), N' قرمز ', N' '), N' زرشکی ', N' '), N' آبی ', N' '), N' سبز ', N' '), N' زرد ', N' '), N' طلایی ', N' '), N' کرم ', N' '), N' نارنجی ', N' '), N' بنفش ', N' '), N' صدفی ', N' '), N' دلفینی ', N' '), N' رنگ ', N' '), N' بدنه ', N' '), N'  ', N' '), N'  ', N' ')) AS Model,
    TRIM(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(N' ' + COALESCE(V.Trim, N'') + N' ', N' سفید صدفی ', N' '), N' نوک مدادی ', N' '), N' نقره ای ', N' '), N' نقره‌ای ', N' '), N' قهوه ای ', N' '), N' قهوه‌ای ', N' '), N' سرمه ای ', N' '), N' سرمه‌ای ', N' '), N' سفید ', N' '), N' مشکی ', N' '), N' سیاه ', N' '), N' طوسی ', N' '), N' خاکستری ', N' '), N' بادمجانی ', N' '), N' قرمز ', N' '), N' زرشکی ', N' '), N' آبی ', N' '), N' سبز ', N' '), N' زرد ', N' '), N' طلایی ', N' '), N' کرم ', N' '), N' نارنجی ', N' '), N' بنفش ', N' '), N' صدفی ', N' '), N' دلفینی ', N' '), N' رنگ ', N' '), N' بدنه ', N' '), N'  ', N' '), N'  ', N' ')) AS Trim) Paintless;

-- Historical parser versions could retain contact numbers in the identity.
-- Never publish a contact-bearing legacy model/trim; re-archiving will rebuild it.
UPDATE V SET InvalidIdentity = 1
FROM #Validation V
WHERE EXISTS (
    SELECT 1 FROM STRING_SPLIT(CONCAT(V.Model, N' ', V.Trim), N' ') T
    WHERE LEN(T.value) >= 10 AND T.value COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^0-9]%'
);

-- Collapse adjacent repeated identity tokens, preserving order and distinct technical words.
-- OPENJSON provides stable zero-based token positions on SQL Server 2017/2019 as
-- well as 2022. STRING_SPLIT's ordinal argument is only available in 2022+.
-- Escape before constructing the JSON array so quotes and backslashes remain data.
UPDATE V SET Model = CASE WHEN M.Value = N'ریرا ری را' THEN N'ریرا' ELSE M.Value END, Trim = T.Value
FROM #Validation V
CROSS APPLY (
    SELECT STRING_AGG(CAST(Token AS nvarchar(max)), N' ') WITHIN GROUP (ORDER BY ordinal) AS Value
    FROM (SELECT J.value AS Token, CONVERT(int,J.[key]) AS ordinal,
                 LAG(J.value) OVER (ORDER BY CONVERT(int,J.[key])) AS PreviousToken
          FROM OPENJSON(N'["' + REPLACE(STRING_ESCAPE(COALESCE(V.Model,N''), 'json'), N' ', N'","') + N'"]') J
          WHERE J.value <> N'') S
    WHERE PreviousToken IS NULL OR Token <> PreviousToken
) M
CROSS APPLY (
    SELECT COALESCE(STRING_AGG(CAST(Token AS nvarchar(max)), N' ') WITHIN GROUP (ORDER BY ordinal), N'') AS Value
    FROM (SELECT J.value AS Token, CONVERT(int,J.[key]) AS ordinal,
                 LAG(J.value) OVER (ORDER BY CONVERT(int,J.[key])) AS PreviousToken
          FROM OPENJSON(N'["' + REPLACE(STRING_ESCAPE(COALESCE(V.Trim,N''), 'json'), N' ', N'","') + N'"]') J
          WHERE J.value <> N'') S
    WHERE PreviousToken IS NULL OR Token <> PreviousToken
) T
WHERE M.Value IS NOT NULL;

WITH Duplicates AS (
    SELECT IsDuplicate, ROW_NUMBER() OVER (PARTITION BY Model, Trim, Year, PriceBillion,
        COALESCE(NULLIF(BlockEvidence,N''),OriginalText) ORDER BY NotAvailable, InvalidIdentity, InvalidPrice, InvalidYear, ConditionUnconfirmed, IsUsed DESC, Id, VehicleIndex) AS DuplicateRank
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
                 OR LOWER(COALESCE(NULLIF(BlockEvidence, N''), N'')) LIKE N'%dct%'
                 OR Evidence.TextValue LIKE N'% اتو %'
                 OR Evidence.TextValue LIKE N'% خودکار %'
                 OR Evidence.TextValue LIKE N'% at %')
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% اتومات%'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% اتو %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% خودکار %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% at %'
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
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% خودکار %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% at %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% cvt %'
            AND N' ' + LOWER(Trim) + N' ' NOT LIKE N'% dct %'
            THEN CONCAT(Trim, N' دنده')
        ELSE Trim END) AS NVARCHAR(200)) COLLATE DATABASE_DEFAULT AS Trim,
    Year, PriceBillion, ChannelUsername, Transmission, BlockEvidence,
    CAST(CASE WHEN IsUsed = 1 THEN 'Used' WHEN ConditionUnconfirmed = 1 THEN 'Unknown'
        ELSE 'Zero' END AS varchar(7)) AS ReferenceCondition,
    CASE WHEN IsUsed = 1 AND Mileage > 0 THEN Mileage END AS ConfirmedMileage,
    CASE WHEN ISNULL(Transmission, 'Unknown') NOT IN ('Automatic','Manual')
         AND (Evidence.TextValue LIKE N'%اتومات%' OR Evidence.TextValue LIKE N'% اتو %'
              OR Evidence.TextValue LIKE N'%خودکار%' OR Evidence.TextValue LIKE N'%دنده%'
              OR Evidence.TextValue LIKE N'%دستی%' OR Evidence.TextValue LIKE N'% cvt %'
              OR Evidence.TextValue LIKE N'% dct %' OR Evidence.TextValue LIKE N'% at %'
              OR Evidence.TextValue LIKE N'% mt %' OR Evidence.TextValue LIKE N'%سرعته%')
         THEN 1 ELSE 0 END AS UnresolvedTransmissionEvidence
    INTO #Eligible
FROM (SELECT * FROM #Validation WHERE Reason = 'Eligible') AS Eligible
CROSS APPLY (SELECT N' ' + LOWER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
    CONCAT(Model, N' ', Trim, N' ', BlockEvidence), NCHAR(8204), N' '),
    NCHAR(10), N' '), NCHAR(13), N' '), N'ي', N'ی'), N'ك', N'ک'), N'/', N' ')) + N' ' AS TextValue) Evidence;
CREATE INDEX IX_Eligible ON #Eligible(Model, Year, Trim, ReferenceCondition) INCLUDE (PriceBillion);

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

SELECT Model, Trim, Year, ReferenceCondition, COUNT(*) AS Samples,
    MIN(PriceBillion) AS MinPrice, MAX(PriceBillion) AS MaxPrice
INTO #ObservedTrims FROM #Eligible GROUP BY Model, Trim, Year, ReferenceCondition;
CREATE INDEX IX_Observed ON #ObservedTrims(Model, Year, Trim, ReferenceCondition);

SELECT ModelKey, TrimKey INTO #IdentityCandidates FROM #CatalogIdentityTrims
UNION
SELECT Model, Trim FROM #ObservedTrims
WHERE Samples >= 3 AND MaxPrice < MinPrice * 1.015;
CREATE INDEX IX_Candidates ON #IdentityCandidates(ModelKey, TrimKey);

-- Aliases are for catalog/display lookup only, after prices and technical
-- identities have been finalized. They do not merge archive price groups.
-- A family is usable only if a real, non-deleted catalog row exists.
    SELECT AliasKey, FamilyKey INTO #CatalogModelAliases FROM (VALUES
        (N'پژو 207', N'207'),
        (N'تارا71', N'تارا'),
        (N'اکلیپس', N'اکلیپس کراس'),
        (N'ایکس 33 کراس', N'x33 cross'),
        (N'ایکس33 کراس', N'x33 cross'),
        (N'پراید وانت', N'151'),
        (N'وانت پراید', N'151'),
        (N'پراید 151', N'151'),
        (N'سایپا 151', N'151'),
        (N'رافور', N'rav4'),
        (N'راوفور', N'rav4'),
        (N'راو فور', N'rav4'),
        (N'تیگو 7 پرومکس', N'تیگو 7 پرو'),
        (N'تیگو 7 پرو مکس', N'تیگو 7 پرو'),
        (N'دیگینیتی', N'دیگنیتی'),
        (N'نیسان دوگانه', N'وانت نیسان دوگانه سوز'),
        (N'هایما اس 8', N'8s'),
        (N'هایما s8', N'8s'),
        (N'هایما 8s', N'8s'),
        (N'هایما اس8', N'8s'),
        (N'چانگان cs 55', N'cs55'),
        (N'چانگان cs55', N'cs55'),
        (N'cs 55', N'cs55'),
        (N'cs55 plus', N'cs55'),
        (N'چانگان uni t', N'uni-t'),
        (N'چانگان uni-t', N'uni-t'),
        (N'uni t', N'uni-t'),
        (N'مزدا ای زد ez60', N'ez60'),
        (N'مزدا ez60', N'ez60'),
        (N'ez-60', N'ez60'),
        (N'وایلندر', N'wildlander'),
        (N'وایلدلندر', N'wildlander'),
        (N'وایلد لندر', N'wildlander'),
        (N'ونزا', N'venza'),
        (N'levin', N'لوین'),
        (N'corolla cross', N'کرولا کراس')
    ) A(AliasKey, FamilyKey);

    SELECT COALESCE(A.FamilyKey, K.ModelKey) AS CarName, K.ModelKey AS SourceModelKey,
        K.TrimKey, K.CompanyKey, TRIM(C.CompanyName) AS CompanyName, TRIM(C.CarName) AS CatalogModelName
    INTO #CatalogDisplayRows
    FROM dbo.Catalog C
    CROSS APPLY (SELECT
        LOWER(TRIM(REPLACE(REPLACE(REPLACE(TRANSLATE(C.CarName, N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789'), NCHAR(8204), N' '), N'  ', N' '), N'  ', N' '))) AS ModelKey,
        LOWER(TRIM(REPLACE(REPLACE(REPLACE(TRANSLATE(ISNULL(C.TrimName,N''), N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789'), NCHAR(8204), N' '), N'  ', N' '), N'  ', N' '))) AS TrimKey,
        LOWER(TRIM(REPLACE(REPLACE(REPLACE(TRANSLATE(C.CompanyName, N'آيك', N'ایک'), NCHAR(8204), N' '), N'  ', N' '), N'  ', N' '))) AS CompanyKey) K
    LEFT JOIN #CatalogModelAliases A ON A.AliasKey = K.ModelKey
    WHERE C.IsDelete = 0 AND K.ModelKey <> N'' AND ISNULL(K.CompanyKey, N'') <> N'';

    SELECT CarName, CompanyName, CompanyKey,
        MIN(CASE WHEN SourceModelKey = CarName THEN CatalogModelName END) AS CanonicalName,
        MIN(CatalogModelName) AS CatalogModelName
    INTO #CatalogDisplayCompanies
    FROM #CatalogDisplayRows GROUP BY CarName, CompanyName, CompanyKey;

SELECT CarName, SourceModelKey AS MatchKey INTO #CatalogModelForms FROM #CatalogDisplayRows
UNION SELECT CarName, CarName FROM #CatalogDisplayCompanies
UNION SELECT L.CarName, A.AliasKey FROM #CatalogDisplayCompanies L JOIN #CatalogModelAliases A ON A.FamilyKey = L.CarName;

-- Only full company names and explicit, reviewed abbreviations are hints;
-- generic words (e.g. "کرمان", "پارس") cannot identify an importer.
-- A reviewed phrase may be scoped to one family AND manufacture year.
-- The 2025 Elantra Full catalog names KTL as the importer; do not make
-- "کرمان" a global alias for either KTL or Kerman Motor.
    SELECT DISTINCT CompanyKey AS HintKey, CompanyKey,
        CAST(NULL AS NVARCHAR(200)) AS FamilyKey, CAST(NULL AS INT) AS HintYear
    INTO #CatalogCompanyForms FROM #CatalogDisplayCompanies
    UNION
    SELECT HintKey, CompanyKey, NULL, NULL FROM (VALUES
        (N'معین', N'معین خودرو ایرانیان'), (N'معین', N'معین موتور'),
        (N'ساتیار', N'ساتیار خودرو اسیا'),
        (N'هرمس', N'هرمس خودرو'),
        (N'یاسین', N'یاسین موتور'),
        (N'نامی', N'الماس خودرو نامی'), (N'نامی', N'نامی خودرو پیشرو')
    ) H(HintKey, CompanyKey)
    UNION SELECT N'فول کرمان', N'ktl', N'النترا', 2025;

WITH IdentityResolved AS
(
    SELECT E.Model,
        COALESCE(Match.TrimKey, E.Trim) AS Trim,
        E.Year, E.PriceBillion, E.ChannelUsername, E.Transmission, E.UnresolvedTransmissionEvidence, E.BlockEvidence,
        E.ReferenceCondition, E.ConfirmedMileage
    FROM #Eligible E
    OUTER APPLY
    (
        SELECT CASE WHEN COUNT(*) = 1 THEN MIN(T.TrimKey) END AS TrimKey
        FROM #IdentityCandidates T
        WHERE T.ModelKey = E.Model
          AND LEFT(E.Trim, LEN(T.TrimKey) + 1) = T.TrimKey + N' '
          AND NOT EXISTS (SELECT 1 FROM STRING_SPLIT(SUBSTRING(E.Trim, LEN(T.TrimKey)+2, 200), N' ') S
              WHERE S.value NOT IN (N'',N'فردا',N'فردایی',N'کفی',N'قابل',N'تحویل',N'فوری',N'روز'))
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
                    AND B.ReferenceCondition = E.ReferenceCondition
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
            PARTITION BY Model, Trim, Year, ReferenceCondition
        ) AS TotalCount,
        ROW_NUMBER() OVER
        (
            PARTITION BY Model, Trim, Year, ReferenceCondition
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
        ReferenceCondition,
        MIN(ConfirmedMileage) AS MinMileage,
        MAX(ConfirmedMileage) AS MaxMileage,
        COUNT(ConfirmedMileage) AS KnownMileageCount,
        MAX(TotalCount) AS TotalCount,
        COUNT(DISTINCT NULLIF(TRIM(ChannelUsername), N'')) AS IndependentSourceCount,
        SUM(CASE WHEN Transmission = 'Automatic' THEN 1 ELSE 0 END) AS AutomaticCount,
        SUM(CASE WHEN Transmission = 'Manual' THEN 1 ELSE 0 END) AS ManualCount,
        SUM(UnresolvedTransmissionEvidence) AS UnresolvedTransmissionEvidenceCount,
        STRING_AGG(CAST(NULLIF(BlockEvidence, N'') AS NVARCHAR(MAX)), NCHAR(31)) AS ColorEvidence,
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
    GROUP BY Model, Trim, Year, ReferenceCondition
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
          AND X.ReferenceCondition = F.ReferenceCondition
          AND X.MaxPrice < X.MinPrice * 1.015
          AND NOT (X.AutomaticCount > 0 AND X.ManualCount > 0)
          AND (X.ReferenceCondition <> 'Used' OR X.MaxMileage IS NULL OR X.MaxMileage - X.MinMileage <= @MaxUsedMileageDifference)
          AND (F.ReferenceCondition <> 'Used' OR F.MinMileage IS NULL OR X.MinMileage IS NULL
               OR ((CASE WHEN F.MaxMileage >= X.MaxMileage THEN F.MaxMileage ELSE X.MaxMileage END)
                   - (CASE WHEN F.MinMileage <= X.MinMileage THEN F.MinMileage ELSE X.MinMileage END) <= @MaxUsedMileageDifference))
    ) P
),
FinalResult AS
(
    SELECT *,
        CASE WHEN AutomaticCount > 0 AND ManualCount > 0 THEN 'TransmissionConflict'
             WHEN MaxPrice >= MinPrice * 1.015 THEN 'PriceSpreadExceeded'
             WHEN ReferenceCondition = 'Used' AND MaxMileage - MinMileage > @MaxUsedMileageDifference THEN 'MileageSpreadExceeded'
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
CatalogLookup AS
(
    SELECT CarName,
        STRING_AGG(CAST(CompanyName AS NVARCHAR(MAX)), N'، ') AS CompanyName,
        COALESCE(MIN(CanonicalName), MIN(CatalogModelName)) AS CatalogModelName
    FROM #CatalogDisplayCompanies GROUP BY CarName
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
    F.ReferenceCondition AS Condition,
    F.MinMileage, F.MaxMileage, F.KnownMileageCount,
    F.TotalCount,
    F.TotalCount AS ValidCount,
    0 AS RemovedCount,
    CAST(F.MedianPrice AS DECIMAL(19,9)) AS MedianPriceBillion,
    CAST(F.MinPrice AS DECIMAL(19,9)) AS MinPriceBillion,
    CAST(F.MaxPrice AS DECIMAL(19,9)) AS MaxPriceBillion,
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
    F.AutomaticCount, F.ManualCount, F.UnresolvedTransmissionEvidenceCount,
    F.ColorEvidence,
    F.PeerGroupCount,
    CAST(F.PeerMinPrice AS DECIMAL(19,9)) AS PeerMinPriceBillion,
    CAST(F.PeerMaxPrice AS DECIMAL(19,9)) AS PeerMaxPriceBillion
FROM CleanedModels F
CROSS APPLY
(
    SELECT LOWER(TRIM(REPLACE(REPLACE(REPLACE(TRANSLATE(F.CleanModel,
        N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789'), NCHAR(8204), N' '), N'  ', N' '), N'  ', N' '))) AS ModelKey,
        LOWER(TRIM(REPLACE(REPLACE(REPLACE(TRANSLATE(CONCAT(F.CleanModel, N' ', F.Trim),
        N'آيك۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩', N'ایک01234567890123456789'), NCHAR(8204), N' '), N'  ', N' '), N'  ', N' '))) AS FullKey
) K
OUTER APPLY
(
    -- Reviewed market-year aliases are display-only. The short Tissan name in
    -- model year 2026 refers to S05 (1405 sales); T1, T2 and G700 were offered
    -- as model year 2027. Do not assign S05 to a bare Tissan of any other year
    -- or to an explicit model code. The historical Vitara family is not the
    -- current Rasa Motor generation. Its supplier needs explicit evidence.
    -- Sources: gadgetnews.net/1185721; car.ir/news/32679-tigard-motor-tissan-t1-t2-national-plate;
    -- car.ir/news/32594-tissan-g700-sale-9-1405; https://www.mashin3.com/car/suzuki/%D8%B3%D9%88%D8%B2%D9%88%DA%A9%DB%8C-%D9%88%DB%8C%D8%AA%D8%A7%D8%B1%D8%A7-vitara.html
    SELECT R.FamilyKey, R.RequireCompanyHint
    FROM (VALUES
        (N'تیسان', N'', 2026, N'تیسان s05', 0),
        (N'tissan', N'', 2026, N'تیسان s05', 0),
        (N'ویتارا', NULL, 2008, N'گرند ویتارا نسل سوم', 1),
        (N'سوزوکی ویتارا', NULL, 2008, N'گرند ویتارا نسل سوم', 1),
        (N'گرند ویتارا', NULL, 2008, N'گرند ویتارا نسل سوم', 1),
        (N'سوزوکی گرند ویتارا', NULL, 2008, N'گرند ویتارا نسل سوم', 1),
        (N'گرند ویتارا نسل سوم', NULL, 2008, N'گرند ویتارا نسل سوم', 1)
    ) R(InputModelKey, InputTrimKey, ModelYear, FamilyKey, RequireCompanyHint)
    WHERE R.InputModelKey = K.ModelKey AND R.ModelYear = F.Year
      AND (R.InputTrimKey IS NULL OR R.InputTrimKey = F.Trim)
      AND EXISTS (SELECT 1 FROM #CatalogDisplayCompanies D WHERE D.CarName = R.FamilyKey)
) ReviewedModel
OUTER APPLY
(
    SELECT CASE WHEN COUNT(*) = 1 THEN MIN(B.CompanyName) END AS CompanyName,
        CASE WHEN COUNT(*) = 1 THEN MIN(B.CatalogModelName) END AS CatalogModelName,
        CASE WHEN COUNT(*) = 1 THEN MIN(B.CarName) END AS CatalogKey
    FROM
    (
        SELECT TOP (1) WITH TIES L.CarName, L.CompanyName, L.CatalogModelName
        FROM CatalogLookup L
        CROSS APPLY
        (
            SELECT TOP (1) OrderRank, MatchLength
            FROM #CatalogModelForms MF
            CROSS APPLY (SELECT CASE
                WHEN ReviewedModel.FamilyKey = L.CarName THEN -1
                WHEN MF.MatchKey = K.ModelKey THEN 0
                WHEN REPLACE(MF.MatchKey,N' ',N'') = REPLACE(K.ModelKey,N' ',N'') THEN 1
                WHEN LEN(MF.MatchKey) >= 2 AND LEFT(K.ModelKey, LEN(MF.MatchKey) + 1) = MF.MatchKey + N' ' THEN 2
                WHEN LEN(MF.MatchKey) >= 2 AND CHARINDEX(N' ' + MF.MatchKey + N' ', N' ' + K.FullKey + N' ') > 0 THEN 3
                END AS OrderRank, LEN(MF.MatchKey) AS MatchLength) R
            WHERE MF.CarName = L.CarName AND R.OrderRank IS NOT NULL
            ORDER BY OrderRank, CASE WHEN OrderRank <= 1 THEN 0 ELSE MatchLength END DESC
        ) M
        -- A bare Tissan brand may not fall back to another brand's short model
        -- token (e.g. the Kerman Motor T9). Require a Tissan family candidate
        -- even when the reviewed year alias is inapplicable.
        WHERE (K.ModelKey NOT IN (N'تیسان', N'tissan') OR L.CarName IN
            (N'تیسان s05', N'تیسان t1', N'تیسان t2', N'تیسان g700'))
        ORDER BY M.OrderRank, CASE WHEN M.OrderRank <= 1 THEN 0 ELSE M.MatchLength END DESC
    ) B
) C
OUTER APPLY
(
    -- The primary catalog lists overlapping candidate trims for both members
    -- of SAIPA Group. The manufacturers' own 1405 exchange disclosures distinguish
    -- SAIPA's GX-L and S from Pars Khodro's GXR-L and RS. Use this evidence only
    -- for the reviewed manufacture year and exact trim/code, not a prefix or
    -- a price-based guess. The observed trailing 6/7 labels are kept verbatim
    -- for price grouping; no meaning is assigned to those numeric tokens.
    -- Sources: https://gadgetnews.net/1238717/saipa-new-base-prices-december-2026/
    -- https://gadgetnews.net/1242308/new-prices-for-pars-khodro-products-azar-1405/
    -- https://t.me/s/saipagroup_ir/3103
    SELECT CASE WHEN COUNT(DISTINCT D.CompanyName) = 1 THEN MIN(D.CompanyName) END AS CompanyName
    FROM (VALUES
        (N'gx', N'سایپا'), (N'gx-l', N'سایپا'), (N'gxl', N'سایپا'),
        (N's', N'سایپا'), (N'اس', N'سایپا'), (N'اس s', N'سایپا'),
        (N'gxr', N'پارس خودرو'), (N'gxr-l', N'پارس خودرو'), (N'gxrl', N'پارس خودرو'),
        (N'gxr 7', N'پارس خودرو'), (N'rs', N'پارس خودرو'), (N'rs 6', N'پارس خودرو')
    ) R(TrimKey, CompanyKey)
    JOIN #CatalogDisplayCompanies D ON D.CarName = C.CatalogKey AND D.CompanyKey = R.CompanyKey
    WHERE C.CatalogKey = N'کوییک' AND F.Year = 2026
      AND (F.Trim = R.TrimKey
        OR EXISTS (SELECT 1 FROM #CatalogDisplayCompanies X
            WHERE X.CarName = C.CatalogKey AND F.Trim = R.TrimKey + N' ' + X.CompanyKey))
) ReviewedManufacturer
OUTER APPLY
(
    -- A shared model can belong to multiple importers; only a unique exact
    -- catalog trim may resolve the company. Never pick an arbitrary importer.
    SELECT CASE WHEN COUNT(DISTINCT CN.CompanyName) = 1 THEN MIN(CN.CompanyName) END AS CompanyName
    FROM #CatalogDisplayRows CN
    WHERE CN.CarName = C.CatalogKey AND CN.TrimKey <> N''
      AND CN.TrimKey = F.Trim
) TrimCompany
CROSS APPLY (SELECT COALESCE(ReviewedManufacturer.CompanyName, TrimCompany.CompanyName) AS CompanyName) TechnicalCompany
OUTER APPLY
(
    -- A company hint must be a complete token sequence and compatible with the
    -- chosen catalog family. A longer explicit name supersedes its abbreviation;
    -- two different hints, or a hint outside this model's catalog, stay unresolved.
    SELECT COUNT(DISTINCT H.HintKey) AS HintCount,
        COUNT(DISTINCT CC.CompanyName) AS CompatibleCompanyCount,
        MIN(CC.CompanyName) AS CompanyName
    FROM #CatalogCompanyForms H
    LEFT JOIN #CatalogDisplayCompanies CC ON CC.CarName = C.CatalogKey AND CC.CompanyKey = H.CompanyKey
    WHERE (LEN(H.HintKey) >= 4 OR H.HintKey = N'ktl')
      AND (H.FamilyKey IS NULL OR H.FamilyKey = C.CatalogKey)
      AND (H.HintYear IS NULL OR H.HintYear = F.Year)
      AND CHARINDEX(N' ' + H.HintKey + N' ', N' ' + K.FullKey + N' ') > 0
      AND NOT EXISTS (
          SELECT 1 FROM #CatalogCompanyForms Longer
          WHERE LEN(Longer.HintKey) > LEN(H.HintKey)
            AND (Longer.FamilyKey IS NULL OR Longer.FamilyKey = C.CatalogKey)
            AND (Longer.HintYear IS NULL OR Longer.HintYear = F.Year)
            AND CHARINDEX(N' ' + H.HintKey + N' ', N' ' + Longer.HintKey + N' ') > 0
            AND CHARINDEX(N' ' + Longer.HintKey + N' ', N' ' + K.FullKey + N' ') > 0
      )
) Hint
CROSS APPLY (SELECT CASE
    WHEN Hint.HintCount = 0 AND ISNULL(ReviewedModel.RequireCompanyHint, 0) = 0
        THEN COALESCE(TechnicalCompany.CompanyName, C.CompanyName)
    WHEN Hint.HintCount = 1 AND Hint.CompatibleCompanyCount = 1
        AND (TechnicalCompany.CompanyName IS NULL OR TechnicalCompany.CompanyName = Hint.CompanyName)
        THEN Hint.CompanyName
    ELSE NULL END AS CompanyName) Resolved
OUTER APPLY
(
    SELECT MIN(RegisteredCompany.Id) AS CompanyId
    FROM dbo.Companies AS RegisteredCompany
    WHERE RegisteredCompany.IsDelete = 0
      AND CHARINDEX(N'،', Resolved.CompanyName) = 0
      AND LOWER(TRANSLATE(TRIM(RegisteredCompany.Name), N'يك', N'یک'))
        = LOWER(TRANSLATE(TRIM(Resolved.CompanyName), N'يك', N'یک'))
) AS Company
ORDER BY F.TotalCount DESC, F.CleanModel, F.Trim, F.Year DESC, F.ReferenceCondition;

SELECT Id AS ArchiveId, ChannelUsername, TelegramMessageId, VehicleIndex, Model, Trim, RawYear, Year, RawPrice, PriceBillion, Condition, Mileage, SaleStatus, Transmission, Reason, NotAvailable, IsUsed, ConditionUnconfirmed, InvalidIdentity, InvalidPrice, PriceEvidenceMissing, InvalidYear, IsDuplicate FROM #Validation ORDER BY Id, VehicleIndex;


