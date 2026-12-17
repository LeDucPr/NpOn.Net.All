-- Development-only sample seed for AccountService (separated from 001_account_schema.sql)
-- Legacy password hash is automatically upgraded to v2$PBKDF2-SHA256 on first login.

INSERT INTO public.acc_srv_account (id, username, password, full_name, phone_number, created_at, updated_at, avatar_url, permission, email, status)
VALUES ('a13a55c8-230d-4e19-b795-1a113d196626', 'KhaBanh', 'jyGimGTAj2niJMgxijU7x7iR1RA=', 'Ngo Ba Kha', '0932748324', '2025-12-23 09:31:07.081391+00', '2026-03-08 13:14:39.539429+00', 'https://example.invalid/avatar.png', 33, 'khalabanh@example.local', 1)
ON CONFLICT (id) DO NOTHING;

INSERT INTO public.acc_srv_account_info (id, acc_srv_account_id, full_name, date_of_birth, gender, occupation, marital_status, bio, website, social_links, identification_number, passport_number, tax_code, company_name, company_address, status, created_at, updated_at, current_lang_code)
VALUES ('5205eeda-4e45-445e-bc23-379a54f9b0b8', 'a13a55c8-230d-4e19-b795-1a113d196626', 'Ngo Ba Kha', '1990-01-01', 1, 'Software Engineer', 'Single', 'Development test account', 'https://example.invalid', 'https://example.invalid/profile', '0123456789', 'C1234567', '1234567890', 'Example Corp', '456 Example Street', 1, '2025-12-27 22:34:03.158284', '2025-12-27 22:34:03.158211', 'VN')
ON CONFLICT (id) DO NOTHING;

INSERT INTO public.acc_srv_account_address (id, acc_srv_account_id, country_id, province_id, district_id, ward_id, address_line, address_type, created_at, updated_at, province_code)
VALUES ('5588cef5-17a2-452c-9911-d60207745646', 'a13a55c8-230d-4e19-b795-1a113d196626', '183e4852-f127-4862-9994-864a9126ff97', 'e2f22eae-8c4c-4bba-a53c-20ec43dff0cf', NULL, NULL, '123 Example Boulevard', 1, '2025-12-27 15:34:03.500152+00', '2025-12-27 15:34:03.500223+00', NULL)
ON CONFLICT (id) DO NOTHING;
