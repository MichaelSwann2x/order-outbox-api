-- Reference schema for OrderOutbox.
-- The API applies the EF Core migration at startup. This file matches that migration.

CREATE DATABASE IF NOT EXISTS `orderoutbox`
  CHARACTER SET utf8mb4
  COLLATE utf8mb4_0900_ai_ci;

USE `orderoutbox`;

CREATE TABLE IF NOT EXISTS `Products` (
  `Id` int NOT NULL AUTO_INCREMENT,
  `Name` varchar(200) NOT NULL,
  `Sku` varchar(64) NOT NULL,
  `Description` varchar(2000) NULL,
  `Price` decimal(18,2) NOT NULL,
  `Stock` int NOT NULL,
  `CreatedAtUtc` datetime(6) NOT NULL,
  `UpdatedAtUtc` datetime(6) NOT NULL,
  PRIMARY KEY (`Id`),
  UNIQUE KEY `IX_Products_Sku` (`Sku`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `Orders` (
  `Id` int NOT NULL AUTO_INCREMENT,
  `OrderNumber` varchar(40) NOT NULL,
  `CustomerName` varchar(200) NOT NULL,
  `Status` varchar(20) NOT NULL,
  `TotalAmount` decimal(18,2) NOT NULL,
  `CreatedAtUtc` datetime(6) NOT NULL,
  PRIMARY KEY (`Id`),
  UNIQUE KEY `IX_Orders_OrderNumber` (`OrderNumber`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `OrderItems` (
  `Id` int NOT NULL AUTO_INCREMENT,
  `OrderId` int NOT NULL,
  `ProductId` int NOT NULL,
  `ProductName` varchar(200) NOT NULL,
  `UnitPrice` decimal(18,2) NOT NULL,
  `Quantity` int NOT NULL,
  PRIMARY KEY (`Id`),
  KEY `IX_OrderItems_OrderId` (`OrderId`),
  CONSTRAINT `FK_OrderItems_Orders_OrderId` FOREIGN KEY (`OrderId`) REFERENCES `Orders` (`Id`) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `OutboxMessages` (
  `Id` bigint NOT NULL AUTO_INCREMENT,
  `EventType` varchar(100) NOT NULL,
  `Payload` longtext NOT NULL,
  `CreatedAtUtc` datetime(6) NOT NULL,
  `ProcessedAtUtc` datetime(6) NULL,
  `RetryCount` int NOT NULL,
  `Error` varchar(1000) NULL,
  `IsDeadLettered` tinyint(1) NOT NULL,
  PRIMARY KEY (`Id`),
  KEY `IX_OutboxMessages_ProcessedAtUtc_IsDeadLettered_CreatedAtUtc` (`ProcessedAtUtc`, `IsDeadLettered`, `CreatedAtUtc`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
