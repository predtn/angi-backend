-- Lets the backend read reco's dish taste vectors, read-only and on this one table.
-- The Agent uses them to put dishes of the light or medium level the user named ("cay nhẹ", "chua vừa") first.
-- Run as a superuser after reco's migrations have created recommendation.dish_vectors:
--   docker exec -i angi-postgres psql -U postgres -d angi < docker/postgres/grant-backend-read-dish-vectors.sql
-- Without it the Agent keeps reco's order for those levels.
GRANT USAGE ON SCHEMA recommendation TO angi_backend;
GRANT SELECT ON recommendation.dish_vectors TO angi_backend;
