SET ROLE miningcore;

CREATE TABLE shares
(
	blockheight BIGINT NOT NULL,
	difficulty DOUBLE PRECISION NOT NULL,
	networkdifficulty DOUBLE PRECISION NOT NULL,
	miner TEXT NOT NULL,
	worker TEXT NULL,
	useragent TEXT NULL,
	ipaddress TEXT NOT NULL,
	source TEXT NULL,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_SHARES_MINER on shares(miner);
CREATE INDEX IDX_SHARES_CREATED ON shares(created);
CREATE INDEX IDX_SHARES_MINER_DIFFICULTY on shares(miner, difficulty);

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
	reward decimal(28,12) NULL,
	source TEXT NULL,
	hash TEXT NULL,
	created TIMESTAMPTZ NOT NULL,

	CONSTRAINT BLOCKS_HEIGHT UNIQUE (blockheight, type) DEFERRABLE INITIALLY DEFERRED
);

CREATE INDEX IDX_BLOCKS_BLOCK_STATUS on blocks(blockheight, status);

CREATE TABLE balances
(
	address TEXT NOT NULL PRIMARY KEY,
	amount decimal(28,12) NOT NULL DEFAULT 0,
	created TIMESTAMPTZ NOT NULL,
	updated TIMESTAMPTZ NOT NULL
);

CREATE TABLE balance_changes
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	address TEXT NOT NULL,
	amount decimal(28,12) NOT NULL DEFAULT 0,
	usage TEXT NULL,
	tags text[] NULL,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_BALANCE_CHANGES_ADDRESS_CREATED on balance_changes(address, created desc);
CREATE INDEX IDX_BALANCE_CHANGES_TAGS on balance_changes USING gin (tags);

CREATE TABLE miner_settings
(
	address TEXT NOT NULL PRIMARY KEY,
	paymentthreshold decimal(28,12) NOT NULL,
	created TIMESTAMPTZ NOT NULL,
	updated TIMESTAMPTZ NOT NULL
);

CREATE TABLE payments
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	address TEXT NOT NULL,
	amount decimal(28,12) NOT NULL,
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
