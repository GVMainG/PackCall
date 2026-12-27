-- Used after seed.sql on the dedicated stand. No workers are running during preparation.
BEGIN;
INSERT INTO campaigns (id, name, message_text, status, created_at, updated_at)
VALUES (:'cid'::uuid, 'performance-synthetic', repeat('x', 64), 0, now(), now());

INSERT INTO campaign_channels (campaign_id, channel) VALUES (:'cid'::uuid, 'email');

INSERT INTO campaign_contacts (campaign_id, contact_id)
SELECT :'cid'::uuid, contact_id FROM contact_channels WHERE channel = 'email';

INSERT INTO deliveries (id, campaign_id, contact_id, channel, address_snapshot,
                        delivery_status, created_at, updated_at)
SELECT gen_random_uuid(), selected.campaign_id, address.contact_id, address.channel, address.address,
       0, now(), now()
FROM campaign_contacts AS selected
JOIN contact_channels AS address USING (contact_id)
WHERE selected.campaign_id = :'cid'::uuid AND address.channel = 'email';
ANALYZE;
COMMIT;
