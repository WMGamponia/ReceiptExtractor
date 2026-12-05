-- Copy of the app's Receipts table as EnsureCreated() makes it (EF's create script; SchemaPatches columns
-- included). Used to build the analyst eval's fixture.db. FixtureSchemaTests (C#) keeps it in step.

CREATE TABLE "Receipts" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_Receipts" PRIMARY KEY,
    "Status" TEXT NOT NULL,
    "OriginalFileName" TEXT NOT NULL,
    "ImagePath" TEXT NOT NULL,
    "ContentType" TEXT NOT NULL,
    "UploadedAtUtc" TEXT NOT NULL,
    "Merchant" TEXT NULL,
    "Date" TEXT NULL,
    "Total" TEXT NULL,
    "VatAmount" TEXT NULL,
    "VatableSales" TEXT NULL,
    "VatExemptSales" TEXT NULL,
    "Discount" TEXT NULL,
    "ServiceCharge" TEXT NULL,
    "Category" TEXT NULL,
    "Flags" TEXT NOT NULL,
    "Confidence" REAL NULL,
    "FieldConfidence" TEXT NOT NULL,
    "ModelOutput" TEXT NULL,
    "Corrections" TEXT NOT NULL,
    "LockedFields" TEXT NOT NULL,
    "ExtractionSeconds" REAL NULL,
    "Error" TEXT NULL,
    "ConfirmedAtUtc" TEXT NULL
);

CREATE INDEX "IX_Receipts_Date" ON "Receipts" ("Date");

CREATE INDEX "IX_Receipts_UploadedAtUtc" ON "Receipts" ("UploadedAtUtc");

