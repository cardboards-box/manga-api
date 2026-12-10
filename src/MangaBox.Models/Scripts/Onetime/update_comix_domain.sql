BEGIN;

-- Destination for this migration. The provider slug is a permanent identity.
SET LOCAL mangabox.comix_domain = 'comix.li';

CREATE OR REPLACE FUNCTION pg_temp.comix_url(old_url text)
RETURNS text LANGUAGE sql STABLE STRICT AS $$
	SELECT regexp_replace(old_url, '^https?://comix\.(to|li|st|ws)(?=[/?#]|$)',
		'https://' || current_setting('mangabox.comix_domain'), 'i');
$$;

CREATE OR REPLACE FUNCTION pg_temp.comix_headers(items mb_headers[])
RETURNS mb_headers[] LANGUAGE sql STABLE STRICT AS $$
	SELECT ARRAY(
		SELECT CASE WHEN lower(h.key) IN ('referer', 'origin')
			THEN ROW(h.key, pg_temp.comix_url(h.value))::mb_headers ELSE items[h.pos] END
		FROM unnest(items) WITH ORDINALITY AS h(key, value, pos)
		ORDER BY h.pos
	);
$$;

CREATE OR REPLACE FUNCTION pg_temp.comix_attributes(items mb_attribute[])
RETURNS mb_attribute[] LANGUAGE sql STABLE STRICT AS $$
	SELECT ARRAY(
		SELECT CASE
			WHEN a.name = 'source' AND lower(a.value) IN ('comix.to', 'comix.li', 'comix.st', 'comix.ws')
				THEN ROW(a.name, current_setting('mangabox.comix_domain'))::mb_attribute
			WHEN a.value ~* '^https?://' THEN ROW(a.name, pg_temp.comix_url(a.value))::mb_attribute
			ELSE items[a.pos] END
		FROM unnest(items) WITH ORDINALITY AS a(name, value, pos)
		ORDER BY a.pos
	);
$$;

WITH changes AS (
	SELECT id, CASE WHEN lower(name) = 'comix.to' THEN 'Comix' ELSE name END AS name,
		pg_temp.comix_url(base_url) AS base_url, pg_temp.comix_url(referer) AS referer,
		pg_temp.comix_headers(headers) AS headers
	FROM mb_sources WHERE slug = 'comix-to'
)
UPDATE mb_sources s SET name = x.name, base_url = x.base_url, referer = x.referer,
	headers = x.headers, updated_at = CURRENT_TIMESTAMP
FROM changes x WHERE s.id = x.id AND (s.name, s.base_url, s.referer, s.headers)
	IS DISTINCT FROM (x.name, x.base_url, x.referer, x.headers);

WITH changes AS (
	SELECT m.id, pg_temp.comix_url(m.url) AS url, pg_temp.comix_url(m.referer) AS referer,
		pg_temp.comix_attributes(m.attributes) AS attributes
	FROM mb_manga m JOIN mb_sources s ON s.id = m.source_id WHERE s.slug = 'comix-to'
)
UPDATE mb_manga m SET url = x.url, referer = x.referer, attributes = x.attributes, updated_at = CURRENT_TIMESTAMP
FROM changes x WHERE m.id = x.id AND (m.url, m.referer, m.attributes)
	IS DISTINCT FROM (x.url, x.referer, x.attributes);

WITH changes AS (
	SELECT c.id, pg_temp.comix_url(c.url) AS url, pg_temp.comix_url(c.external_url) AS external_url,
		pg_temp.comix_attributes(c.attributes) AS attributes
	FROM mb_chapters c JOIN mb_manga m ON m.id = c.manga_id
	JOIN mb_sources s ON s.id = m.source_id WHERE s.slug = 'comix-to'
)
UPDATE mb_chapters c SET url = x.url, external_url = x.external_url, attributes = x.attributes,
	updated_at = CURRENT_TIMESTAMP
FROM changes x WHERE c.id = x.id AND (c.url, c.external_url, c.attributes)
	IS DISTINCT FROM (x.url, x.external_url, x.attributes);

WITH changes AS (
	SELECT i.id, pg_temp.comix_url(i.url) AS url, pg_temp.comix_headers(i.headers) AS headers
	FROM mb_images i JOIN mb_manga m ON m.id = i.manga_id
	JOIN mb_sources s ON s.id = m.source_id WHERE s.slug = 'comix-to'
)
UPDATE mb_images i SET url = x.url, headers = x.headers,
	url_hash = CASE WHEN i.url IS DISTINCT FROM x.url THEN NULL ELSE i.url_hash END,
	updated_at = CURRENT_TIMESTAMP
FROM changes x WHERE i.id = x.id AND (i.url, i.headers) IS DISTINCT FROM (x.url, x.headers);

COMMIT;
