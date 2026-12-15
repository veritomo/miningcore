SET ROLE miningcore;

CREATE TABLE miners
(
	id INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
	address TEXT NOT NULL UNIQUE,
	created TIMESTAMPTZ NOT NULL DEFAULT now()
);

CREATE TABLE workers
(
	id INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
	miner_id INT NOT NULL REFERENCES miners(id),
	name TEXT NOT NULL,
	last_ip TEXT NULL,
	last_useragent TEXT NULL,
	last_seen TIMESTAMPTZ NOT NULL DEFAULT now(),

	CONSTRAINT workers_miner_name_unique UNIQUE (miner_id, name)
);

CREATE INDEX idx_workers_miner_last_seen ON workers (miner_id, last_seen DESC);

CREATE TABLE shares
(
	blockheight BIGINT NOT NULL,
	difficulty DOUBLE PRECISION NOT NULL,
	networkdifficulty DOUBLE PRECISION NOT NULL,
	miner_id INT NOT NULL,
	worker_id INT NOT NULL,
	created TIMESTAMPTZ NOT NULL
) PARTITION BY RANGE (created);

CREATE INDEX idx_shares_created_brin ON shares USING brin (created);
CREATE INDEX idx_shares_miner_created ON shares (miner_id, created DESC);

CREATE TABLE blocks
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	blockheight BIGINT NOT NULL,
	networkdifficulty DOUBLE PRECISION NOT NULL,
	status TEXT NOT NULL,
	type TEXT NULL,
	confirmationprogress FLOAT NOT NULL DEFAULT 0,
	effort FLOAT NULL,
	transactionconfirmationdata TEXT NOT NULL,
	miner TEXT NULL,
	reward BIGINT NULL,
	hash TEXT NULL,
	created TIMESTAMPTZ NOT NULL,

	CONSTRAINT BLOCKS_HEIGHT UNIQUE (blockheight, type) DEFERRABLE INITIALLY DEFERRED
);

CREATE INDEX IDX_BLOCKS_BLOCK_STATUS on blocks(blockheight, status);

CREATE TABLE balances
(
	address TEXT NOT NULL PRIMARY KEY,
	amount BIGINT NOT NULL DEFAULT 0,
	created TIMESTAMPTZ NOT NULL,
	updated TIMESTAMPTZ NOT NULL
);

CREATE TABLE balance_changes
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	address TEXT NOT NULL,
	amount BIGINT NOT NULL DEFAULT 0,
	usage TEXT NULL,
	tags text[] NULL,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_BALANCE_CHANGES_ADDRESS_CREATED on balance_changes(address, created desc);
CREATE INDEX IDX_BALANCE_CHANGES_TAGS on balance_changes USING gin (tags);

CREATE TABLE miner_settings
(
	address TEXT NOT NULL PRIMARY KEY,
	paymentthreshold BIGINT NOT NULL,
	created TIMESTAMPTZ NOT NULL,
	updated TIMESTAMPTZ NOT NULL
);

CREATE TABLE payments
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	address TEXT NOT NULL,
	amount BIGINT NOT NULL,
	transactionconfirmationdata TEXT NOT NULL,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_PAYMENTS_ADDRESS on payments(address);

CREATE TABLE poolstats
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	connectedminers INT NOT NULL DEFAULT 0,
	poolhashrate DOUBLE PRECISION NOT NULL DEFAULT 0,
	sharespersecond DOUBLE PRECISION NOT NULL DEFAULT 0,
	networkhashrate DOUBLE PRECISION NOT NULL DEFAULT 0,
	networkdifficulty DOUBLE PRECISION NOT NULL DEFAULT 0,
	lastnetworkblocktime TIMESTAMPTZ NULL,
	blockheight BIGINT NOT NULL DEFAULT 0,
	connectedpeers INT NOT NULL DEFAULT 0,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_POOLSTATS_CREATED on poolstats(created);

CREATE TABLE minerstats
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	miner TEXT NOT NULL,
	worker TEXT NOT NULL,
	hashrate DOUBLE PRECISION NOT NULL DEFAULT 0,
	sharespersecond DOUBLE PRECISION NOT NULL DEFAULT 0,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_MINERSTATS_CREATED on minerstats(created);
CREATE INDEX IDX_MINERSTATS_MINER_CREATED on minerstats(miner, created);
CREATE INDEX IDX_MINERSTATS_MINER_WORKER_CREATED_HASHRATE on minerstats(miner,worker,created desc,hashrate);

CREATE TABLE pps_state
(
	id SMALLINT PRIMARY KEY CHECK (id = 1),
	last_settled_created TIMESTAMPTZ NOT NULL,
	updated TIMESTAMPTZ NOT NULL
);

CREATE TABLE pps_accruals
(
	address TEXT NOT NULL PRIMARY KEY,
	fractional_sats NUMERIC(28, 12) NOT NULL DEFAULT 0,
	updated TIMESTAMPTZ NOT NULL
);

CREATE TABLE pool_reserves
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	entry_type TEXT NOT NULL,
	amount_sats BIGINT NOT NULL,
	block_height BIGINT NULL,
	note TEXT NULL,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX idx_pool_reserves_created ON pool_reserves (created DESC);
