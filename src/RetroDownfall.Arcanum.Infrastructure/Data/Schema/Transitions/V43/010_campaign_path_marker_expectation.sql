ALTER TABLE campaign_path_identities
    ADD COLUMN MarkerExpected INTEGER NOT NULL DEFAULT 1 CHECK (MarkerExpected IN (0, 1));
