@echo off
REM Set SMS_BRIDGE_API_KEY to the bridge's current API key before running.
if "%SMS_BRIDGE_API_KEY%"=="" (echo Set SMS_BRIDGE_API_KEY first.& exit /b 1)
REM Test without API key (expect 401)
curl -v -L -X POST ^
  -H "Content-Type: application/json" ^
  -d "{\"PhoneNumber\":\"+6421467784\",\"Message\":\"Debug test without key\",\"SenderId\":\"MYSENDER\"}" ^
  https://sms-bridge.au.ngrok.io/smsgateway/send-sms

echo.
REM Test with API key (expect 200)
curl -v -L -X POST ^
  -H "Content-Type: application/json" ^
  -H "X-API-Key: %SMS_BRIDGE_API_KEY%" ^
  -d "{\"PhoneNumber\":\"+6421467784\",\"Message\":\"Debug test with key\",\"SenderId\":\"MYSENDER\"}" ^
  https://sms-bridge.au.ngrok.io/smsgateway/send-sms
